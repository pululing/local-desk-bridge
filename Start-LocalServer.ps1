<#
.SYNOPSIS
    Starts the local Blue Archive 1.96.480345 private server (Shittim-Server Release + mitmproxy 12.3.1).
    Run from an elevated (Administrator) PowerShell prompt so mitmproxy local:BlueArchive.exe (WinDivert) can intercept traffic.
    Press Ctrl+C in the Shittim-Server window when finished so all client patches & grap64.dll restore cleanly.
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [switch]$NoProxy,
    [switch]$WebUI
)

$ErrorActionPreference = "Stop"

$root = "d:\GameDownload\BlueArchive"
$dotnet = Join-Path $root "tools\dotnet\dotnet.exe"
$mitmVenv = Join-Path $root "tools\mitm-venv\Scripts"
$mitmBin = if ($WebUI) { Join-Path $mitmVenv "mitmweb.exe" } else { Join-Path $mitmVenv "mitmdump.exe" }
$serverBinDir = Join-Path $root "Shittim-Server\Shittim-Server\bin\Release\net10.0"
$redirectDir = Join-Path $root "Shittim-Server\Scripts\redirect_server_mitmproxy"
$grapStub = Join-Path $root "Shittim-Server\Scripts\grap64.dll"

foreach ($req in @($dotnet, $mitmBin, (Join-Path $serverBinDir "Shittim-Server.dll"), (Join-Path $redirectDir "redirect_server.py"), $grapStub)) {
    if (!(Test-Path $req)) {
        throw "Required component missing: $req"
    }
}

# Check elevation if launching local-process mitmproxy (WinDivert requires Administrator)
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $NoProxy -and -not $isAdmin) {
    Write-Warning "mitmproxy --mode local:BlueArchive.exe uses WinDivert and requires Administrator privileges."
    Write-Host "Re-run this script from an Administrator PowerShell window, or run:" -ForegroundColor Yellow
    Write-Host "  Start-Process powershell -Verb RunAs -ArgumentList '-NoExit','-ExecutionPolicy','Bypass','-File','d:\GameDownload\BlueArchive\Start-LocalServer.ps1'" -ForegroundColor Cyan
    exit 1
}

# Check mitmproxy CA trust
$hasCa = (Get-ChildItem Cert:\CurrentUser\Root, Cert:\LocalMachine\Root -ErrorAction SilentlyContinue | Where-Object { $_.Subject -match 'mitmproxy' }).Count -gt 0
if (-not $NoProxy -and -not $hasCa) {
    Write-Warning "mitmproxy Root CA is not installed in Windows Root Store yet!"
    Write-Host "Run d:\GameDownload\BlueArchive\Setup-MitmCA.ps1 first so Blue Archive trusts local HTTPS interception." -ForegroundColor Yellow
}

# Ensure NGS service is stopped before launch
$ngs = Get-Service -Name "NGS" -ErrorAction SilentlyContinue
if ($ngs -and $ngs.Status -ne 'Stopped') {
    Write-Host "Stopping Nexon Game Security (NGS) service..." -ForegroundColor Yellow
    Stop-Service -Name "NGS" -Force -ErrorAction SilentlyContinue
}

# Launch Shittim-Server in its own console window (close via Ctrl+C to cleanly restore patched client files)
Write-Host "Starting Shittim-Server (1.96.480345)..." -ForegroundColor Green
$serverCmd = @"
`$env:DOTNET_ROOT = '$root\tools\dotnet'
`$env:SHITTIM_CLIENT_GRAP64_STUB_PATH = '$grapStub'
Set-Location '$serverBinDir'
& '$dotnet' Shittim-Server.dll
"@
$serverEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($serverCmd))
Start-Process powershell -ArgumentList "-NoExit", "-ExecutionPolicy", "Bypass", "-EncodedCommand", $serverEncoded

# Wait for /health
Write-Host "Waiting for http://127.0.0.1:5000/health ..." -ForegroundColor Cyan
$ready = $false
$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 1
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:5000/health" -TimeoutSec 2 -UseBasicParsing
        if ($r.StatusCode -eq 200) {
            $ready = $true
            break
        }
    } catch {}
}

if (-not $ready) {
    throw "Shittim-Server did not respond on http://127.0.0.1:5000/health within 60s. Check the Shittim-Server console window."
}
Write-Host "Shittim-Server is READY (API :5000, Gateway :5100, IRC :6667)." -ForegroundColor Green

if ($NoProxy) {
    Write-Host "-NoProxy specified; skipping mitmproxy." -ForegroundColor DarkGray
    exit 0
}

# Launch mitmproxy intercepting ONLY BlueArchive.exe
$mitmArgs = @("--no-http2", "-s", "redirect_server.py", "--set", "termlog_verbosity=warn", "--mode", "local:BlueArchive.exe")
if ($WebUI) {
    $mitmArgs += "--no-web-open-browser"
}

Write-Host "Starting $(Split-Path $mitmBin -Leaf) (--mode local:BlueArchive.exe)..." -ForegroundColor Green
$offlineEnv = if ($Offline) { "`$env:SHITTIM_OFFLINE_MODE = '1'" } else { "" }
$mitmCmd = @"
$offlineEnv
`$env:SHITTIM_REDIRECT_LOG = '$root\redirect_requests.log'
Set-Location '$redirectDir'
& '$mitmBin' $($mitmArgs -join ' ')
"@
$mitmEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($mitmCmd))
Start-Process powershell -ArgumentList "-NoExit", "-ExecutionPolicy", "Bypass", "-EncodedCommand", $mitmEncoded

Write-Host ""
Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "  Local Blue Archive 1.96.480345 Server is READY!" -ForegroundColor Green
Write-Host "  - API:     http://127.0.0.1:5000  (Admin: /api/admin/status)" -ForegroundColor White
Write-Host "  - Gateway: http://127.0.0.1:5100" -ForegroundColor White
if ($WebUI) {
Write-Host "  - MitmUI:  http://127.0.0.1:8081" -ForegroundColor White
}
Write-Host "  - Next:    Click Play on Blue Archive in Steam." -ForegroundColor Yellow
Write-Host "  - Exit:    Close game first, then Ctrl+C in BOTH windows." -ForegroundColor Yellow
Write-Host "  - Restore: Run d:\GameDownload\BlueArchive\Restore-SteamClient.ps1 if needed." -ForegroundColor DarkGray
Write-Host "=====================================================" -ForegroundColor Cyan
