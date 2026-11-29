<#
.SYNOPSIS
    Opens the built-in Blue Archive Local Trainer Web UI (http://127.0.0.1:5000/trainer).
#>
$ErrorActionPreference = "Stop"
$url = "http://127.0.0.1:5000/trainer"

try {
    $resp = Invoke-WebRequest -Uri "http://127.0.0.1:5000/health" -TimeoutSec 2 -UseBasicParsing
    if ($resp.StatusCode -ne 200) {
        throw "Unexpected health status: $($resp.StatusCode)"
    }
} catch {
    Write-Warning "Shittim-Server is not running on http://127.0.0.1:5000 yet."
    Write-Host "Start it first with:" -ForegroundColor Yellow
    Write-Host "  powershell -ExecutionPolicy Bypass -File d:\GameDownload\BlueArchive\Start-Standalone.ps1 -ForceRestart" -ForegroundColor Cyan
    exit 1
}

Write-Host "Opening Blue Archive Trainer: $url" -ForegroundColor Green
Start-Process $url
