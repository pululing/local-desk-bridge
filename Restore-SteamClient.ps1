<#
.SYNOPSIS
    Restores D:\Steam\steamapps\common\BlueArchive to the pristine 1.96.480345 baseline
    from d:\GameDownload\BlueArchive\backup_1.96.480345 and verifies every SHA-256 hash.
#>
[CmdletBinding()]
param(
    [string]$SteamDir = "D:\Steam\steamapps\common\BlueArchive",
    [string]$BackupDir = "d:\GameDownload\BlueArchive\backup_1.96.480345"
)

$ErrorActionPreference = "Stop"

if (Get-Process -Name "BlueArchive" -ErrorAction SilentlyContinue) {
    throw "BlueArchive.exe is currently running. Close the game before restoring."
}

$manifestPath = Join-Path $BackupDir "manifest.json"
if (!(Test-Path $manifestPath)) {
    throw "Backup manifest not found: $manifestPath"
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$allOk = $true

foreach ($item in $manifest) {
    $src = Join-Path $BackupDir $item.RelativePath
    $dst = Join-Path $SteamDir $item.RelativePath
    if (!(Test-Path $src)) {
        Write-Warning "Missing backup file: $src"
        $allOk = $false
        continue
    }

    New-Item -ItemType Directory -Force -Path (Split-Path $dst -Parent) | Out-Null
    Copy-Item -LiteralPath $src -Destination $dst -Force
    $actual = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToLower()
    if ($actual -ne $item.SHA256) {
        Write-Error ("HASH MISMATCH for {0}: expected {1}, got {2}" -f $item.RelativePath, $item.SHA256, $actual)
        $allOk = $false
    } else {
        Write-Host ("RESTORED OK: {0} (sha256={1})" -f $item.RelativePath, $actual) -ForegroundColor Green
    }
}

# Clean up any Shittim patch sidecar/backup files left in SteamDir
$sidecars = @(
    "GameAssembly.dll.shittim_steam_offline_patch.json",
    "BlueArchive_Data\il2cpp_data\Metadata\global-metadata.dat.shittim_patch.json",
    "BlueArchive_Data\Plugins\x86_64\gamescale.core.dll.shittim_native_ias_patch.json",
    "BlueArchive_Data\Plugins\x86_64\grap64.dll.bak",
    "BlueArchive_Data\Plugins\x86_64\steam_api64.dll.bak",
    "steam_appid.txt"
)
foreach ($sc in $sidecars) {
    $p = Join-Path $SteamDir $sc
    if (Test-Path $p) {
        Remove-Item -LiteralPath $p -Force
        Write-Host "Removed sidecar: $sc" -ForegroundColor DarkGray
    }
}
$steamSettingsDir = Join-Path $SteamDir "BlueArchive_Data\Plugins\x86_64\steam_settings"
if (Test-Path $steamSettingsDir) {
    Remove-Item -LiteralPath $steamSettingsDir -Recurse -Force
    Write-Host "Removed directory: BlueArchive_Data\Plugins\x86_64\steam_settings" -ForegroundColor DarkGray
}

$szPak = Join-Path $SteamDir "BlueArchive_Data\Plugins\x86_64\ToyWebView\locales\sz.pak"
$szPakPremods = "$szPak.premods"
if (Test-Path $szPakPremods) {
    Copy-Item -LiteralPath $szPakPremods -Destination $szPak -Force
    Remove-Item -LiteralPath $szPakPremods -Force
    Write-Host "Restored sz.pak from sz.pak.premods" -ForegroundColor Green
}

if (-not $allOk) {
    exit 1
}
Write-Host "`nAll 1.96.480345 client files restored and SHA-256 verified." -ForegroundColor Cyan
