<#
.SYNOPSIS
    Launches Blue Archive 1.96.480345 completely standalone WITHOUT Steam running!
    Uses:
      - server_standalone\Shittim-Server.dll (1.96.480345 + gamescale v1.5.6.0 patch + IssueGameTokenByTicket fix)
      - Goldberg Steam Emulator (gbe_fork regular x64, FileVersion 08.33.09.23) managed automatically
      - grap64.dll stub (blocks NGS / BlackCat64.sys kernel driver)
      - mitmproxy 12.3.1 (--mode local:BlueArchive.exe)
    Run from an Administrator PowerShell window.
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [switch]$WebUI,
    [switch]$NoLaunch,
    [switch]$ForceRestart
)

$ErrorActionPreference = "Stop"

$root = "d:\GameDownload\BlueArchive"
$dotnet = Join-Path $root "tools\dotnet\dotnet.exe"
$mitmVenv = Join-Path $root "tools\mitm-venv\Scripts"
$mitmBin = if ($WebUI) { Join-Path $mitmVenv "mitmweb.exe" } else { Join-Path $mitmVenv "mitmdump.exe" }
$serverDir = Join-Path $root "server_standalone"
$redirectDir = Join-Path $root "Shittim-Server\Scripts\redirect_server_mitmproxy"
$gameDir = "D:\Steam\steamapps\common\BlueArchive"
$gameExe = Join-Path $gameDir "BlueArchive.exe"

foreach ($req in @($dotnet, $mitmBin, (Join-Path $serverDir "Shittim-Server.dll"), (Join-Path $serverDir "steam_emu\steam_api64.dll"), (Join-Path $serverDir "grap64_stub.dll"), (Join-Path $redirectDir "redirect_server.py"), $gameExe)) {
    if (!(Test-Path $req)) {
        throw "Required component missing: $req"
    }
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Warning "mitmproxy --mode local:BlueArchive.exe uses WinDivert and requires Administrator privileges."
    Write-Host "Re-run from an Administrator PowerShell window, or run:" -ForegroundColor Yellow
    Write-Host "  Start-Process powershell -Verb RunAs -ArgumentList '-NoExit','-ExecutionPolicy','Bypass','-File','d:\GameDownload\BlueArchive\Start-Standalone.ps1'" -ForegroundColor Cyan
    exit 1
}

# Ensure old BlueArchive / Shittim-Server / mitmproxy instances do not collide on ports 5000/5100
if (Get-Process -Name "BlueArchive" -ErrorAction SilentlyContinue) {
    throw "BlueArchive.exe is currently running. Close the game first."
}

$port5000 = Get-NetTCPConnection -LocalPort 5000 -State Listen -ErrorAction SilentlyContinue
if ($port5000) {
    if ($ForceRestart) {
        Write-Host "Stopping previous server & proxy instances..." -ForegroundColor Yellow
        $oldPids = $port5000 | Select-Object -ExpandProperty OwningProcess -Unique
        foreach ($oldPid in $oldPids) {
            Stop-Process -Id $oldPid -Force -ErrorAction SilentlyContinue
        }
        Get-Process -Name "mitmdump","mitmweb" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        $stopDeadline = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $stopDeadline) {
            $stillAlive = $oldPids | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }
            if (-not $stillAlive) { break }
            Start-Sleep -Milliseconds 250
        }
        Start-Sleep -Milliseconds 500
    } else {
        Write-Warning "Port 5000 is already in use (PID: $(($port5000 | Select-Object -ExpandProperty OwningProcess -Unique) -join ', '))."
        Write-Host "Close the old Shittim-Server & mitmproxy windows (Ctrl+C), OR re-run with -ForceRestart." -ForegroundColor Yellow
        exit 1
    }
}

# Apply any staged Shittim-Server binary update now that the old dotnet process has released file locks
$stagingDir = Join-Path $root "server_standalone_staging"
if (Test-Path $stagingDir) {
    Write-Host "Applying staged Shittim-Server update from $stagingDir ..." -ForegroundColor Cyan
    $preserveDirs = @("Config", "Data", "Resources", "logs", "steam_emu")
    $preserveFiles = @("shittim.sqlite3", "grap64_stub.dll", "appsettings.json", "appsettings.Development.json")
    Get-ChildItem -LiteralPath $stagingDir | ForEach-Object {
        if ($_.PSIsContainer) {
            if ($preserveDirs -notcontains $_.Name) {
                Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $serverDir $_.Name) -Recurse -Force
            }
        } else {
            if ($preserveFiles -notcontains $_.Name) {
                Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $serverDir $_.Name) -Force
            }
        }
    }
    $stagedTrainerDir = Join-Path $stagingDir "Resources\Trainer"
    if (Test-Path $stagedTrainerDir) {
        $liveTrainerDir = Join-Path $serverDir "Resources\Trainer"
        New-Item -ItemType Directory -Path $liveTrainerDir -Force | Out-Null
        Copy-Item -Path (Join-Path $stagedTrainerDir "*") -Destination $liveTrainerDir -Recurse -Force
    }
    $stagedDll = Join-Path $stagingDir "Shittim-Server.dll"
    $liveDll = Join-Path $serverDir "Shittim-Server.dll"
    if ((Test-Path $stagedDll) -and ((Get-FileHash -LiteralPath $stagedDll -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $liveDll -Algorithm SHA256).Hash)) {
        throw "Failed to verify staged Shittim-Server.dll update."
    }
    Remove-Item -LiteralPath $stagingDir -Recurse -Force
    Write-Host "Staged Shittim-Server update applied successfully." -ForegroundColor Green
}

$hasCa = (Get-ChildItem Cert:\CurrentUser\Root, Cert:\LocalMachine\Root -ErrorAction SilentlyContinue | Where-Object { $_.Subject -match 'mitmproxy' }).Count -gt 0
if (-not $hasCa) {
    Write-Warning "mitmproxy Root CA is not installed in Windows Root Store yet! Run d:\GameDownload\BlueArchive\Setup-MitmCA.ps1 first."
}

$ngs = Get-Service -Name "NGS" -ErrorAction SilentlyContinue
if ($ngs -and $ngs.Status -ne 'Stopped') {
    Write-Host "Stopping Nexon Game Security (NGS) service..." -ForegroundColor Yellow
    Stop-Service -Name "NGS" -Force -ErrorAction SilentlyContinue
}

# 1. Start Shittim-Server (deploys RSA-4096, Steam offline + billing bypass 8/8, gamescale 1.5.6.0 9/9, grap64 stub, gbe_fork steam_api64 + steam_settings)
Write-Host "Starting standalone Shittim-Server (1.96.480345, Steam-free)..." -ForegroundColor Green
$serverCmd = @"
`$env:DOTNET_ROOT = '$root\tools\dotnet'
`$env:SHITTIM_AUTO_MANAGE_STEAM_EMU = 'true'
`$env:SHITTIM_CLIENT_GRAP64_STUB_PATH = '$serverDir\grap64_stub.dll'
`$env:SHITTIM_CLIENT_STEAM_EMU_DLL_PATH = '$serverDir\steam_emu\steam_api64.dll'
Set-Location '$serverDir'
& '$dotnet' Shittim-Server.dll
"@
$serverEncoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($serverCmd))
Start-Process powershell -ArgumentList "-NoExit", "-ExecutionPolicy", "Bypass", "-EncodedCommand", $serverEncoded

Write-Host "Waiting for http://127.0.0.1:5000/health ..." -ForegroundColor Cyan
$ready = $false
$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 1
    try {
        if ((Invoke-WebRequest -Uri "http://127.0.0.1:5000/health" -TimeoutSec 2 -UseBasicParsing).StatusCode -eq 200) {
            $ready = $true
            break
        }
    } catch {}
}
if (-not $ready) {
    throw "Shittim-Server did not answer on http://127.0.0.1:5000/health within 60s. Check its console window."
}
Write-Host "Shittim-Server is READY (API :5000, Gateway :5100, Steam Emu deployed)." -ForegroundColor Green

# 2. Start mitmproxy (local process mode for BlueArchive.exe)
$mitmArgs = @("--no-http2", "-s", "redirect_server.py", "--set", "termlog_verbosity=warn", "--set", "connection_strategy=lazy", "--mode", "local:BlueArchive.exe")
if ($WebUI) { $mitmArgs += "--no-web-open-browser" }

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

Start-Sleep -Seconds 2

# 3. Directly launch BlueArchive.exe WITHOUT Steam!
if (-not $NoLaunch) {
    $clientLog = Join-Path $root "ba_client.log"
    Write-Host "Launching BlueArchive.exe directly with -steam -logFile $clientLog (Steam client NOT required)..." -ForegroundColor Cyan
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $gameExe
    $psi.WorkingDirectory = $gameDir
    $psi.Arguments = "-steam -logFile `"$clientLog`""
    $psi.UseShellExecute = $false
    $psi.Environment["SteamAppId"] = "3557620"
    $psi.Environment["SteamGameId"] = "3557620"
    foreach ($proxyVar in @("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy")) {
        $psi.Environment.Remove($proxyVar) | Out-Null
    }
    $psi.Environment["NO_PROXY"] = "*"
    $psi.Environment["no_proxy"] = "*"
    [System.Diagnostics.Process]::Start($psi) | Out-Null
}

Write-Host ""
Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "  Blue Archive 1.96.480345 Standalone (Steam-Free) READY!" -ForegroundColor Green
Write-Host "  - Steam client is NOT required (can be completely closed)" -ForegroundColor White
Write-Host "  - API:     http://127.0.0.1:5000  | Gateway: :5100" -ForegroundColor White
Write-Host "  - Trainer: http://127.0.0.1:5000/trainer  (or run Open-Trainer.ps1)" -ForegroundColor Cyan
Write-Host "  - Logs:    $root\ba_client.log" -ForegroundColor White
Write-Host "             $root\redirect_requests.log" -ForegroundColor White
Write-Host "             $serverDir\logs\" -ForegroundColor White
Write-Host "  - Exit:    Close game -> Ctrl+C in server & mitm windows" -ForegroundColor Yellow
Write-Host "  - Restore: $root\Restore-SteamClient.ps1" -ForegroundColor DarkGray
Write-Host "==========================================================" -ForegroundColor Cyan
