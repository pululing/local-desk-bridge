using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BlueArchiveLauncher.Services;

public sealed record GameDirDetectionResult(string Path, bool Found, string Source);

/// <summary>
/// Cross-PC portable deployment helpers: Steam library auto-discovery, Config.json synchronization,
/// automatic first-run client baseline snapshotting, and Desktop shortcut creation.
/// </summary>
public static class PortableDeploymentService
{
    private static readonly string[] BaselineRelativeFiles =
    [
        "GameAssembly.dll",
        @"BlueArchive_Data\il2cpp_data\Metadata\global-metadata.dat",
        @"BlueArchive_Data\Plugins\x86_64\gamescale.core.dll",
        @"BlueArchive_Data\Plugins\x86_64\grap64.dll",
        @"BlueArchive_Data\Plugins\x86_64\steam_api64.dll"
    ];

    private static readonly string[] PatchMarkerFiles =
    [
        "GameAssembly.dll.shittim_steam_offline_patch.json",
        @"BlueArchive_Data\il2cpp_data\Metadata\global-metadata.dat.shittim_patch.json",
        @"BlueArchive_Data\Plugins\x86_64\gamescale.core.dll.shittim_native_ias_patch.json",
        @"BlueArchive_Data\Plugins\x86_64\grap64.dll.bak",
        @"BlueArchive_Data\Plugins\x86_64\steam_api64.dll.bak"
    ];

    public static bool IsValidGameDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        try
        {
            var full = Path.GetFullPath(dir.Trim());
            return File.Exists(Path.Combine(full, "BlueArchive.exe")) &&
                   Directory.Exists(Path.Combine(full, "BlueArchive_Data"));
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizeSelectedGamePath(string selectedPath)
    {
        var trimmed = selectedPath.Trim().Trim('"');
        if (File.Exists(trimmed) &&
            string.Equals(Path.GetFileName(trimmed), "BlueArchive.exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(Path.GetFullPath(trimmed)) ?? trimmed;
        }
        return Path.GetFullPath(trimmed);
    }

    public static GameDirDetectionResult DetectGameDirectory(string? savedOverride, string? configuredDir)
    {
        if (IsValidGameDirectory(savedOverride))
            return new GameDirDetectionResult(Path.GetFullPath(savedOverride!), true, "手动指定");

        if (IsValidGameDirectory(configuredDir))
            return new GameDirDetectionResult(Path.GetFullPath(configuredDir!), true, "当前配置");

        // 1. Discover from Windows Registry Steam installation + libraryfolders.vdf
        foreach (var steamRoot in EnumerateSteamRootsFromRegistry())
        {
            var direct = Path.Combine(steamRoot, "steamapps", "common", "BlueArchive");
            if (IsValidGameDirectory(direct))
                return new GameDirDetectionResult(Path.GetFullPath(direct), true, "Steam 自动探测");

            var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath))
                continue;
            try
            {
                var vdfText = File.ReadAllText(vdfPath, Encoding.UTF8);
                foreach (var libPath in ParseSteamLibraryFoldersVdf(vdfText))
                {
                    var candidate = Path.Combine(libPath, "steamapps", "common", "BlueArchive");
                    if (IsValidGameDirectory(candidate))
                        return new GameDirDetectionResult(Path.GetFullPath(candidate), true, "Steam 库自动探测");
                }
            }
            catch
            {
            }
        }

        // 2. Probe common install paths across all ready local drives
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                var root = drive.RootDirectory.FullName;
                var probes = new[]
                {
                    Path.Combine(root, "Steam", "steamapps", "common", "BlueArchive"),
                    Path.Combine(root, "SteamLibrary", "steamapps", "common", "BlueArchive"),
                    Path.Combine(root, "Program Files (x86)", "Steam", "steamapps", "common", "BlueArchive"),
                    Path.Combine(root, "Program Files", "Steam", "steamapps", "common", "BlueArchive"),
                    Path.Combine(root, "Games", "Steam", "steamapps", "common", "BlueArchive"),
                    Path.Combine(root, "Games", "BlueArchive"),
                    Path.Combine(root, "BlueArchive")
                };
                foreach (var candidate in probes)
                {
                    if (IsValidGameDirectory(candidate))
                        return new GameDirDetectionResult(Path.GetFullPath(candidate), true, "本地磁盘自动探测");
                }
            }
            catch
            {
            }
        }

        var fallback = !string.IsNullOrWhiteSpace(configuredDir)
            ? configuredDir!
            : @"C:\Program Files (x86)\Steam\steamapps\common\BlueArchive";
        return new GameDirDetectionResult(fallback, false, "未找到");
    }

    public static IReadOnlyList<string> ParseSteamLibraryFoldersVdf(string vdfContent)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(vdfContent))
            return results;

        // Matches `"path"   "D:\\SteamLibrary"` and legacy `"1"   "D:\\SteamLibrary"`
        var regex = new Regex("\"(?:path|\\d+)\"\\s+\"([A-Za-z]:(?:\\\\\\\\|/|\\\\)[^\"]+)\"", RegexOptions.Compiled);
        foreach (Match m in regex.Matches(vdfContent))
        {
            var raw = m.Groups[1].Value.Replace(@"\\", @"\").Replace('/', '\\').Trim();
            if (raw.Length >= 3 && seen.Add(raw))
                results.Add(raw);
        }
        return results;
    }

    private static IEnumerable<string> EnumerateSteamRootsFromRegistry()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queries = new (RegistryHive Hive, RegistryView View, string SubKey, string ValueName)[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamPath"),
            (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamExe"),
            (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath"),
            (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath")
        };

        foreach (var (hive, view, subKey, valueName) in queries)
        {
            string? val = null;
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                val = key?.GetValue(valueName) as string;
            }
            catch
            {
            }
            if (string.IsNullOrWhiteSpace(val))
                continue;
            val = val.Replace('/', '\\').Trim();
            if (val.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                val = Path.GetDirectoryName(val) ?? val;
            if (Directory.Exists(val) && seen.Add(val))
                yield return val;
        }
    }

    public static (bool Ok, bool Changed, string Message) SyncServerConfigGameDir(string configJsonPath, string gameDir)
    {
        try
        {
            if (!File.Exists(configJsonPath))
                return (false, false, "未找到服务端配置文件。");

            var raw = File.ReadAllText(configJsonPath, Encoding.UTF8);
            var node = JsonNode.Parse(raw);
            if (node is not JsonObject root || root["ServerConfiguration"] is not JsonObject sc)
                return (false, false, "配置文件结构无效。");

            var current = sc["ClientInstallDirectory"]?.GetValue<string>() ?? "";
            if (string.Equals(current.TrimEnd('\\'), gameDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return (true, false, "游戏目录配置已同步。");

            sc["ClientInstallDirectory"] = gameDir;
            var formatted = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configJsonPath, formatted + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return (true, true, $"已自动同步游戏目录到服务端配置：{gameDir}");
        }
        catch (Exception ex)
        {
            return (false, false, $"同步游戏目录配置失败：{ex.Message}");
        }
    }

    public static string ResolveBestBackupDir(string workspaceRoot)
    {
        var primary = Path.Combine(workspaceRoot, "backup_1.96.480345");
        if (File.Exists(Path.Combine(primary, "manifest.json")))
            return primary;
        var auto = Path.Combine(workspaceRoot, "backup_auto");
        if (File.Exists(Path.Combine(auto, "manifest.json")))
            return auto;
        return primary;
    }

    public static bool HasAnyBackupBaseline(string workspaceRoot) =>
        File.Exists(Path.Combine(workspaceRoot, "backup_1.96.480345", "manifest.json")) ||
        File.Exists(Path.Combine(workspaceRoot, "backup_auto", "manifest.json"));

    /// <summary>
    /// On a fresh PC deployed without backup_1.96.480345, automatically snapshots clean original client files
    /// into backup_auto before the first launch so "Restore Original Files" always works safely.
    /// </summary>
    public static (bool Created, string Message) EnsureAutoBaselineBackup(string workspaceRoot, string gameDir)
    {
        if (HasAnyBackupBaseline(workspaceRoot))
            return (false, "原版备份基线已就绪。");
        if (!IsValidGameDirectory(gameDir))
            return (false, "游戏目录无效，跳过自动备份。");

        // Do not snapshot already-patched client files as clean baseline
        foreach (var marker in PatchMarkerFiles)
        {
            if (File.Exists(Path.Combine(gameDir, marker)))
                return (false, "检测到游戏文件当前处于非初始状态，跳过自动创建基线。");
        }

        try
        {
            var autoDir = Path.Combine(workspaceRoot, "backup_auto");
            Directory.CreateDirectory(autoDir);
            var manifest = new List<BackupManifestEntry>();
            foreach (var rel in BaselineRelativeFiles)
            {
                var src = Path.Combine(gameDir, rel);
                if (!File.Exists(src))
                    continue;
                var dst = Path.Combine(autoDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: true);
                using var fs = File.OpenRead(dst);
                var hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                manifest.Add(new BackupManifestEntry(rel, hash));
            }

            if (manifest.Count == 0)
                return (false, "未找到可备份的核心客户端文件。");

            var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(autoDir, "manifest.json"), json, new UTF8Encoding(false));
            return (true, $"首次运行已自动备份 {manifest.Count} 个原版游戏文件。");
        }
        catch (Exception ex)
        {
            return (false, $"自动备份原版文件失败：{ex.Message}");
        }
    }

    public static (bool Ok, string Message) CreateDesktopShortcut(string launcherExePath, string shortcutName = "蔚蓝档案")
    {
        try
        {
            if (!File.Exists(launcherExePath))
                return (false, "未找到启动器主程序。");

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var lnkPath = Path.Combine(desktop, $"{shortcutName}.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return (false, "当前系统不支持自动创建快捷方式。");

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = launcherExePath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(launcherExePath) ?? "";
            shortcut.IconLocation = $"{launcherExePath},0";
            shortcut.Description = "蔚蓝档案桌面启动器";
            shortcut.Save();
            return (true, $"已在桌面创建「{shortcutName}」快捷方式。");
        }
        catch (Exception ex)
        {
            return (false, $"创建桌面快捷方式失败：{ex.Message}");
        }
    }
}
