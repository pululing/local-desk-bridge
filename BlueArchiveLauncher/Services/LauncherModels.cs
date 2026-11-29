using System.IO;
using System.Text.Json;

namespace BlueArchiveLauncher.Services;

public sealed record LauncherPaths(
    string WorkspaceRoot,
    string DotnetExe,
    string PortablePythonExe,
    string MitmRunnerScript,
    string MitmSitePackages,
    string MitmdumpExe,
    string ServerDir,
    string StagingDir,
    string ServerDll,
    string ConfigJsonPath,
    string RedirectDir,
    string RedirectScript,
    string GameDir,
    string GameExe,
    bool GameFound,
    string GameDirSource,
    string BackupDir,
    string ClientLogPath,
    string RedirectLogPath,
    string SettingsPath,
    string ProxyPidPath)
{
    public bool HasPortableProxyRuntime =>
        (File.Exists(PortablePythonExe) && File.Exists(MitmRunnerScript) && Directory.Exists(MitmSitePackages)) ||
        File.Exists(MitmdumpExe);

    public bool HasPortableDotnetRuntime => File.Exists(DotnetExe) && File.Exists(ServerDll);

    public static LauncherPaths Resolve(string? baseDirOverride = null, string? savedGameDirOverride = null)
    {
        var baseDir = Path.GetFullPath(baseDirOverride ?? AppContext.BaseDirectory);
        var root = FindWorkspaceRoot(baseDir);

        var serverDir = Path.Combine(root, "server_standalone");
        var configJsonPath = Path.Combine(serverDir, "Config", "Config.json");
        var configuredDir = ReadConfiguredGameDir(configJsonPath);
        var detected = PortableDeploymentService.DetectGameDirectory(savedGameDirOverride, configuredDir);

        return new LauncherPaths(
            WorkspaceRoot: root,
            DotnetExe: Path.Combine(root, "tools", "dotnet", "dotnet.exe"),
            PortablePythonExe: Path.Combine(root, "tools", "python313", "python.exe"),
            MitmRunnerScript: Path.Combine(root, "tools", "run_mitmdump.py"),
            MitmSitePackages: Path.Combine(root, "tools", "mitm-venv", "Lib", "site-packages"),
            MitmdumpExe: Path.Combine(root, "tools", "mitm-venv", "Scripts", "mitmdump.exe"),
            ServerDir: serverDir,
            StagingDir: Path.Combine(root, "server_standalone_staging"),
            ServerDll: Path.Combine(serverDir, "Shittim-Server.dll"),
            ConfigJsonPath: configJsonPath,
            RedirectDir: Path.Combine(root, "Shittim-Server", "Scripts", "redirect_server_mitmproxy"),
            RedirectScript: Path.Combine(root, "Shittim-Server", "Scripts", "redirect_server_mitmproxy", "redirect_server.py"),
            GameDir: detected.Path,
            GameExe: Path.Combine(detected.Path, "BlueArchive.exe"),
            GameFound: detected.Found,
            GameDirSource: detected.Source,
            BackupDir: PortableDeploymentService.ResolveBestBackupDir(root),
            ClientLogPath: Path.Combine(root, "ba_client.log"),
            RedirectLogPath: Path.Combine(root, "redirect_requests.log"),
            SettingsPath: Path.Combine(baseDir, "launcher_settings.json"),
            ProxyPidPath: Path.Combine(baseDir, "proxy.pid"));
    }

    public static string FindWorkspaceRoot(string startDir)
    {
        var dir = new DirectoryInfo(startDir);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "server_standalone", "Shittim-Server.dll")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetParent(startDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName
               ?? startDir;
    }

    public static string? ReadConfiguredGameDir(string configJsonPath)
    {
        try
        {
            if (!File.Exists(configJsonPath))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(configJsonPath));
            if (doc.RootElement.TryGetProperty("ServerConfiguration", out var sc) &&
                sc.TryGetProperty("ClientInstallDirectory", out var val))
            {
                var path = val.GetString();
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
            }
        }
        catch
        {
        }
        return null;
    }

    public List<string> ValidateRequiredFiles()
    {
        var missing = new List<string>();
        var required = new[]
        {
            DotnetExe,
            ServerDll,
            Path.Combine(ServerDir, "steam_emu", "steam_api64.dll"),
            Path.Combine(ServerDir, "grap64_stub.dll"),
            RedirectScript,
            GameExe
        };
        foreach (var p in required)
        {
            if (!File.Exists(p))
                missing.Add(p);
        }
        if (!HasPortableProxyRuntime)
            missing.Add(PortablePythonExe);
        return missing;
    }
}

public sealed class LauncherSettings
{
    public bool OfflineMode { get; set; } = false;
    public bool AutoStopOnExit { get; set; } = true;
    public string? GameDirOverride { get; set; }

    public static LauncherSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var parsed = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(path));
                if (parsed != null)
                    return parsed;
            }
        }
        catch
        {
        }
        return new LauncherSettings();
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed record LogEntry(long Id, string Time, string Source, string Level, string Message);

public sealed class LogRingBuffer
{
    private readonly int _capacity;
    private readonly Queue<LogEntry> _entries = new();
    private readonly object _gate = new();
    private long _nextId = 1;

    public LogRingBuffer(int capacity = 600)
    {
        _capacity = Math.Max(32, capacity);
    }

    public LogEntry Append(string source, string level, string message)
    {
        lock (_gate)
        {
            var entry = new LogEntry(_nextId++, DateTime.Now.ToString("HH:mm:ss"), source, level, message);
            _entries.Enqueue(entry);
            while (_entries.Count > _capacity)
                _entries.Dequeue();
            return entry;
        }
    }

    public List<LogEntry> Snapshot()
    {
        lock (_gate)
            return _entries.ToList();
    }

    public void Clear()
    {
        lock (_gate)
            _entries.Clear();
    }
}

public sealed record TrainerSummary(
    string? AccountName,
    int? AccountLevel,
    long? ActionPoint,
    long? Credits,
    long? Pyroxene,
    bool InfiniteAp,
    bool UnlimitedShop,
    bool UnlimitedCashShop);

public sealed record LauncherStatusSnapshot(
    bool IsAdmin,
    bool HasMitmCa,
    bool ServerRunning,
    bool ServerManagedByLauncher,
    bool ProxyRunning,
    bool GameRunning,
    bool Busy,
    string BusyText,
    string HintText,
    string HintKind,
    string GameVersion,
    string GameDir,
    bool GameFound,
    string GameDirSource,
    bool PortableRuntimeReady,
    bool HasBackupBaseline,
    string WorkspaceRoot,
    bool OfflineMode,
    bool AutoStopOnExit,
    TrainerSummary? Trainer,
    List<string> MissingFiles);

public sealed record BackupManifestEntry(string RelativePath, string SHA256);
