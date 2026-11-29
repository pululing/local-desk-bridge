<#
.SYNOPSIS
    Extracts official game CGs, logo, and icons from the user's own local Steam Blue Archive
    installation into BlueArchiveLauncher\UI\assets\ and BlueArchiveLauncher\Assets\.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\extract_game_assets.ps1
#>
param(
    [string]$GameDir = "",
    [string]$SteamDir = "",
    [string]$OutRoot = ""
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutRoot)) {
    $OutRoot = Join-Path $repoRoot 'BlueArchiveLauncher'
}

function Find-SteamRoot {
    foreach ($reg in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam')) {
        try {
            $p = (Get-ItemProperty -Path $reg -ErrorAction Stop).SteamPath
            if (-not $p) { $p = (Get-ItemProperty -Path $reg -ErrorAction Stop).InstallPath }
            if ($p -and (Test-Path $p)) { return ($p -replace '/', '\') }
        } catch {}
    }
    return ""
}

function Find-BlueArchiveDir([string]$steamRoot) {
    $candidates = New-Object System.Collections.Generic.List[string]
    if ($steamRoot) {
        $candidates.Add((Join-Path $steamRoot 'steamapps\common\BlueArchive'))
        $vdf = Join-Path $steamRoot 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            $txt = Get-Content $vdf -Raw -Encoding UTF8
            foreach ($m in [regex]::Matches($txt, '"(?:path|\d+)"\s+"([A-Za-z]:(?:\\\\|/|\\)[^"]+)"')) {
                $lib = $m.Groups[1].Value.Replace('\\', '\').Replace('/', '\')
                $candidates.Add((Join-Path $lib 'steamapps\common\BlueArchive'))
            }
        }
    }
    foreach ($d in [System.IO.DriveInfo]::GetDrives()) {
        if ($d.IsReady -and $d.DriveType -eq 'Fixed') {
            $r = $d.RootDirectory.FullName
            $candidates.Add((Join-Path $r 'Steam\steamapps\common\BlueArchive'))
            $candidates.Add((Join-Path $r 'SteamLibrary\steamapps\common\BlueArchive'))
            $candidates.Add((Join-Path $r 'Program Files (x86)\Steam\steamapps\common\BlueArchive'))
        }
    }
    foreach ($c in $candidates) {
        if ($c -and (Test-Path (Join-Path $c 'BlueArchive.exe'))) { return $c }
    }
    return ""
}

if ([string]::IsNullOrWhiteSpace($SteamDir)) { $SteamDir = Find-SteamRoot }
if ([string]::IsNullOrWhiteSpace($GameDir))  { $GameDir = Find-BlueArchiveDir $SteamDir }

if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir 'BlueArchive.exe'))) {
    throw "Could not auto-detect BlueArchive.exe. Pass -GameDir 'D:\Steam\steamapps\common\BlueArchive'."
}

$uiAssets = Join-Path $OutRoot 'UI\assets'
$appAssets = Join-Path $OutRoot 'Assets'
New-Item -ItemType Directory -Force -Path $uiAssets, $appAssets | Out-Null

Add-Type -AssemblyName System.Drawing

# 1. Extract executable icon -> Assets\BlueArchive.ico & UI\assets\icon.png
$exePath = Join-Path $GameDir 'BlueArchive.exe'
$ico = [System.Drawing.Icon]::ExtractAssociatedIcon($exePath)
if ($ico) {
    $fs = [System.IO.File]::Create((Join-Path $appAssets 'BlueArchive.ico'))
    $ico.Save($fs)
    $fs.Close()
    $bmp = $ico.ToBitmap()
    $bmp.Save((Join-Path $uiAssets 'icon.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    $ico.Dispose()
    Write-Output "[OK] Extracted BlueArchive.ico & icon.png"
}

# 2. Copy Steam library hero & logo if present in Steam librarycache\3557620
if ($SteamDir) {
    $lc = Join-Path $SteamDir 'appcache\librarycache\3557620'
    if (Test-Path $lc) {
        $hero = Get-ChildItem $lc -Recurse -Filter 'library_hero.jpg' -ErrorAction SilentlyContinue | Select-Object -First 1
        $logo = Get-ChildItem $lc -Recurse -Filter 'logo.png' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hero) { Copy-Item $hero.FullName (Join-Path $uiAssets 'hero.jpg') -Force; Write-Output "[OK] Copied hero.jpg" }
        if ($logo) { Copy-Item $logo.FullName (Join-Path $uiAssets 'logo.png') -Force; Write-Output "[OK] Copied logo.png" }
    }
}

# 3. Carve 4 full-HD official in-game cutscene CGs from CS.molru (compiled C# scanner, <0.2s)
$molru = Join-Path $GameDir 'BlueArchive_Data\StreamingAssets\PUB\Resource\GameData\MediaResources\UIs\03_Scenario\01_Background\CS.molru'
if (Test-Path $molru) {
    $carverCs = @'
using System;
using System.Collections.Generic;
using System.IO;

public static class MolruJpegCarver
{
    public static List<string> ExtractSelected(string molruPath, string outDir, int[] targetIndices, string[] targetNames)
    {
        byte[] data = File.ReadAllBytes(molruPath);
        int n = data.Length;
        var map = new Dictionary<int, string>();
        int maxIdx = 0;
        for (int i = 0; i < targetIndices.Length; i++) {
            map[targetIndices[i]] = targetNames[i];
            if (targetIndices[i] > maxIdx) maxIdx = targetIndices[i];
        }
        var saved = new List<string>();
        int pos = 0, foundIdx = 0;
        while (pos < n - 4 && foundIdx <= maxIdx)
        {
            int soi = -1;
            for (int i = pos; i < n - 4; i++)
            {
                if (data[i] == 0xFF && data[i + 1] == 0xD8 && data[i + 2] == 0xFF)
                {
                    byte m = data[i + 3];
                    if (m == 0xE0 || m == 0xE1 || m == 0xDB || m == 0xFE) { soi = i; break; }
                }
            }
            if (soi < 0) break;

            int p = soi + 2;
            bool ok = false;
            while (p + 4 <= n)
            {
                if (data[p] != 0xFF) break;
                while (p < n && data[p] == 0xFF) p++;
                if (p >= n) break;
                byte marker = data[p++];
                if (marker == 0xD9) { ok = true; break; }
                if (marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) continue;
                if (p + 2 > n) break;
                int segLen = (data[p] << 8) | data[p + 1];
                if (segLen < 2 || p + segLen > n) break;
                p += segLen;
                if (marker == 0xDA)
                {
                    while (p + 1 < n)
                    {
                        if (data[p] == 0xFF)
                        {
                            byte nxt = data[p + 1];
                            if (nxt == 0x00 || (nxt >= 0xD0 && nxt <= 0xD7)) { p += 2; continue; }
                            if (nxt == 0xFF) { p++; continue; }
                            break;
                        }
                        p++;
                    }
                }
            }
            if (ok && (p - soi) >= 200000)
            {
                string name;
                if (map.TryGetValue(foundIdx, out name))
                {
                    string dst = Path.Combine(outDir, name);
                    using (var fs = File.Create(dst)) fs.Write(data, soi, p - soi);
                    saved.Add(name + " (" + (p - soi) + " bytes)");
                }
                foundIdx++;
                pos = p;
            }
            else
            {
                pos = soi + 3;
            }
        }
        return saved;
    }
}
'@
    Add-Type -TypeDefinition $carverCs
    $res = [MolruJpegCarver]::ExtractSelected(
        $molru,
        $uiAssets,
        [int[]]@(6, 53, 9, 50),
        [string[]]@('cg_card_trainer.jpg', 'cg_card_recruit.jpg', 'cg_card_raid.jpg', 'cg_card_archive.jpg'))
    foreach ($item in $res) { Write-Output "[OK] Extracted $item" }
} else {
    Write-Warning "CS.molru not found at $molru; carousel CG cards skipped."
}
Write-Output "Done extracting local game assets to $OutRoot"
