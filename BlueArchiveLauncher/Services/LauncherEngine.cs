using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace BlueArchiveLauncher.Services;

public sealed class LauncherEngine : IDisposable
{
    private const string HealthUrl = "http://127.0.0.1:5000/health";
    private const string TrainerStateUrl = "http://127.0.0.1:5000/api/trainer/state";
    private const string ShutdownUrl = "http://127.0.0.1:5000/api/trainer/shutdown";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2.5) };
    private readonly SemaphoreSlim _opGate = new(1, 1);
    private readonly object _logFileLock = new();
    private readonly string _launcherLogFile;

    private Process? _serverProcess;
    private Process? _proxyProcess;
    private Process? _gameProcess;

    private volatile bool _busy;
    private string _busyText = "";
    private string _hintText = "运行环境已就绪，点击「开始游戏」即可前往基沃托斯。";
    private string _hintKind = "info";
    private bool _lastProxyOfflineMode;

    public LauncherPaths Paths { get; private set; }
    public LauncherSettings Settings { get; }
    public LogRingBuffer Logs { get; } = new(800);

    public event Action<LogEntry>? LogReceived;
    public event Action? StateChanged;

    public LauncherEngine(LauncherPaths? paths = null)
    {
        var defaultSettingsPath = paths?.SettingsPath ?? Path.Combine(AppContext.BaseDirectory, "launcher_settings.json");
        Settings = LauncherSettings.Load(defaultSettingsPath);
        Paths = paths ?? LauncherPaths.Resolve(savedGameDirOverride: Settings.GameDirOverride);
        _lastProxyOfflineMode = Settings.OfflineMode;
        _launcherLogFile = Path.Combine(Path.GetDirectoryName(Paths.SettingsPath) ?? AppContext.BaseDirectory, "launcher.log");
        try
        {
            if (File.Exists(_launcherLogFile) && new FileInfo(_launcherLogFile).Length > 2 * 1024 * 1024)
                File.WriteAllText(_launcherLogFile, string.Empty);
        }
        catch { }

        if (Paths.GameFound)
        {
            var sync = PortableDeploymentService.SyncServerConfigGameDir(Paths.ConfigJsonPath, Paths.GameDir);
            if (sync.Changed)
                EmitLog("Launcher", "info", sync.Message);
        }
        else
        {
            SetHint("未自动检测到游戏目录，请点击「更改」选择 BlueArchive.exe。", "warn");
        }

        EmitLog("Launcher", "info", $"启动器初始化完成，工作目录：{Paths.WorkspaceRoot}，游戏目录：{Paths.GameDir} ({Paths.GameDirSource})");
    }

    public bool HasRunningServicesSync() =>
        (_serverProcess != null && !_serverProcess.HasExited) ||
        IsPort5000Listening() ||
        IsProxyRunning() ||
        HostsManager.HasManagedBlock();

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool IsMitmCaInstalled()
    {
        foreach (var loc in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var store = new X509Store(StoreName.Root, loc);
                store.Open(OpenFlags.ReadOnly);
                if (store.Certificates.Cast<X509Certificate2>().Any(c =>
                        c.Subject.Contains("mitmproxy", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            catch
            {
            }
        }
        return false;
    }

    public bool IsGameRunning()
    {
        if (_gameProcess != null && !_gameProcess.HasExited)
            return true;
        return Process.GetProcessesByName("BlueArchive").Length > 0;
    }

    public bool IsProxyRunning()
    {
        if (_proxyProcess != null && !_proxyProcess.HasExited)
            return true;
        if (TryGetTrackedProxyProcess(out var tracked))
        {
            tracked.Dispose();
            return true;
        }
        return Process.GetProcessesByName("mitmdump").Length > 0 ||
               Process.GetProcessesByName("mitmweb").Length > 0;
    }

    private bool TryGetTrackedProxyProcess(out Process proc)
    {
        proc = null!;
        try
        {
            if (!File.Exists(Paths.ProxyPidPath))
                return false;
            var raw = File.ReadAllText(Paths.ProxyPidPath).Trim();
            if (!int.TryParse(raw, out var pid) || pid <= 4)
                return false;
            var candidate = Process.GetProcessById(pid);
            if (candidate.HasExited)
            {
                candidate.Dispose();
                return false;
            }
            var pname = candidate.ProcessName;
            if (pname.Equals("python", StringComparison.OrdinalIgnoreCase) ||
                pname.Equals("mitmdump", StringComparison.OrdinalIgnoreCase))
            {
                proc = candidate;
                return true;
            }
            candidate.Dispose();
        }
        catch
        {
        }
        return false;
    }

    private void SaveTrackedProxyPid(int pid)
    {
        try { File.WriteAllText(Paths.ProxyPidPath, pid.ToString()); } catch { }
    }

    private void ClearTrackedProxyPid()
    {
        try { if (File.Exists(Paths.ProxyPidPath)) File.Delete(Paths.ProxyPidPath); } catch { }
    }

    public async Task<bool> IsServerHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(HealthUrl, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPort5000Listening()
    {
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            return props.GetActiveTcpListeners().Any(ep => ep.Port == 5000);
        }
        catch
        {
            return false;
        }
    }

    public async Task<TrainerSummary?> QueryTrainerSummaryAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(TrainerStateUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            static bool ReadBool(JsonElement obj, string prop)
            {
                if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) &&
                    v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return v.GetBoolean();
                return false;
            }

            static long? ReadCurrency(JsonElement cur, string pascalName, string camelName)
            {
                if (cur.ValueKind != JsonValueKind.Object) return null;
                if (cur.TryGetProperty(pascalName, out var vp) && vp.TryGetInt64(out var np)) return np;
                if (cur.TryGetProperty(camelName, out var vc) && vc.TryGetInt64(out var nc)) return nc;
                return null;
            }

            var infAp = ReadBool(root, "infiniteAp");
            var unlShop = ReadBool(root, "unlimitedShop");
            var unlCash = ReadBool(root, "unlimitedCashShop");
            var selectedId = root.TryGetProperty("selectedAccountId", out var sid) && sid.TryGetInt64(out var sidVal)
                ? sidVal : 0L;

            string? name = null;
            int? level = null;
            long? ap = null;
            long? credits = null;
            long? pyro = null;

            if (root.TryGetProperty("accounts", out var accs) &&
                accs.ValueKind == JsonValueKind.Array &&
                accs.GetArrayLength() > 0)
            {
                JsonElement acc = accs[0];
                if (selectedId > 0)
                {
                    foreach (var item in accs.EnumerateArray())
                    {
                        if (item.TryGetProperty("serverId", out var idEl) && idEl.TryGetInt64(out var idv) && idv == selectedId)
                        {
                            acc = item;
                            break;
                        }
                    }
                }

                if (acc.TryGetProperty("nickname", out var nick)) name = nick.GetString();
                if (acc.TryGetProperty("level", out var lv) && lv.TryGetInt32(out var lvv)) level = lvv;
                if (acc.TryGetProperty("currencies", out var cur) && cur.ValueKind == JsonValueKind.Object)
                {
                    ap = ReadCurrency(cur, "ActionPoint", "actionPoint");
                    credits = ReadCurrency(cur, "Gold", "gold");
                    var gemTotal = ReadCurrency(cur, "Gem", "gem");
                    var gPaid = ReadCurrency(cur, "GemPaid", "gemPaid") ?? 0;
                    var gBonus = ReadCurrency(cur, "GemBonus", "gemBonus") ?? 0;
                    pyro = gemTotal ?? (gPaid + gBonus);
                }
            }

            return new TrainerSummary(name, level, ap, credits, pyro, infAp, unlShop, unlCash);
        }
        catch
        {
            return null;
        }
    }

    public async Task<LauncherStatusSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var serverUp = await IsServerHealthyAsync(ct);
        var trainer = serverUp ? await QueryTrainerSummaryAsync(ct) : null;
        return new LauncherStatusSnapshot(
            IsAdmin: IsElevated(),
            HasMitmCa: IsMitmCaInstalled(),
            ServerRunning: serverUp,
            ServerManagedByLauncher: _serverProcess != null && !_serverProcess.HasExited,
            ProxyRunning: IsProxyRunning(),
            GameRunning: IsGameRunning(),
            Busy: _busy,
            BusyText: _busyText,
            HintText: _hintText,
            HintKind: _hintKind,
            GameVersion: "1.96.480345",
            GameDir: Paths.GameDir,
            GameFound: Paths.GameFound,
            GameDirSource: Paths.GameDirSource,
            PortableRuntimeReady: Paths.HasPortableDotnetRuntime && Paths.HasPortableProxyRuntime,
            HasBackupBaseline: PortableDeploymentService.HasAnyBackupBaseline(Paths.WorkspaceRoot),
            WorkspaceRoot: Paths.WorkspaceRoot,
            OfflineMode: Settings.OfflineMode,
            AutoStopOnExit: Settings.AutoStopOnExit,
            Trainer: trainer,
            MissingFiles: Paths.ValidateRequiredFiles());
    }

    public async Task<(bool Ok, string Message)> SetGameDirectoryAsync(string selectedPath, CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            if (IsGameRunning())
                return (false, "游戏正在运行中，请先关闭游戏窗口再更改目录。");

            var dir = PortableDeploymentService.NormalizeSelectedGamePath(selectedPath);
            if (!PortableDeploymentService.IsValidGameDirectory(dir))
            {
                const string err = "所选目录未包含 BlueArchive.exe 或 BlueArchive_Data，请重新选择正确的游戏安装目录。";
                SetHint(err, "warn");
                return (false, err);
            }

            Settings.GameDirOverride = dir;
            Settings.Save(Paths.SettingsPath);
            Paths = LauncherPaths.Resolve(savedGameDirOverride: dir);
            var sync = PortableDeploymentService.SyncServerConfigGameDir(Paths.ConfigJsonPath, dir);
            EmitLog("Launcher", "info", $"已切换游戏目录：{dir} ({sync.Message})");
            SetHint($"游戏目录已更新：{dir}", "ok");
            return (true, "游戏目录已更新并同步配置");
        }
        finally
        {
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public async Task<(bool Ok, string Message)> AutoDetectGameDirectoryAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            if (IsGameRunning())
                return (false, "游戏正在运行中，请先关闭游戏窗口再重新探测。");

            var detected = PortableDeploymentService.DetectGameDirectory(null, null);
            if (!detected.Found)
            {
                const string err = "未在常见 Steam 库或磁盘根目录探测到游戏，请点击「更改目录」手动选择 BlueArchive.exe。";
                SetHint(err, "warn");
                return (false, err);
            }

            Settings.GameDirOverride = detected.Path;
            Settings.Save(Paths.SettingsPath);
            Paths = LauncherPaths.Resolve(savedGameDirOverride: detected.Path);
            var sync = PortableDeploymentService.SyncServerConfigGameDir(Paths.ConfigJsonPath, detected.Path);
            EmitLog("Launcher", "info", $"自动探测成功 ({detected.Source})：{detected.Path} ({sync.Message})");
            SetHint($"已自动识别游戏目录（{detected.Source}）：{detected.Path}", "ok");
            return (true, $"已识别游戏目录（{detected.Source}）");
        }
        finally
        {
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public (bool Ok, string Message) CreateDesktopShortcut()
    {
        var exePath = Path.Combine(AppContext.BaseDirectory, "BlueArchiveLauncher.exe");
        var res = PortableDeploymentService.CreateDesktopShortcut(exePath, "蔚蓝档案");
        EmitLog("Launcher", res.Ok ? "info" : "warn", res.Message);
        if (res.Ok)
            SetHint(res.Message, "ok");
        StateChanged?.Invoke();
        return res;
    }

    public void UpdateSettings(bool? offlineMode, bool? autoStopOnExit)
    {
        if (offlineMode.HasValue)
            Settings.OfflineMode = offlineMode.Value;
        if (autoStopOnExit.HasValue)
            Settings.AutoStopOnExit = autoStopOnExit.Value;
        Settings.Save(Paths.SettingsPath);
        SetHint(Settings.OfflineMode
            ? "已切换为离线模式：完全本地运行，无需连接外网。"
            : "已切换为完整模式：支持按需获取在线资源。", "info");
        StateChanged?.Invoke();
    }

    public async Task<(bool Ok, string Message)> EnsureServerReadyAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            return await EnsureServerReadyCoreAsync(ct);
        }
        finally
        {
            SetBusy(false, "");
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public async Task<(bool Ok, string Message)> LaunchGameAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            if (!Paths.GameFound)
            {
                const string msg = "未检测到游戏安装目录，请点击主页「更改」或选单中的「更改游戏目录」选择 BlueArchive.exe。";
                SetHint(msg, "warn");
                return (false, msg);
            }

            var missing = Paths.ValidateRequiredFiles();
            if (missing.Count > 0)
            {
                var msg = $"缺少必要组件：{string.Join("；", missing.Select(Path.GetFileName))}";
                SetHint(msg, "error");
                return (false, msg);
            }

            if (!IsElevated())
            {
                const string msg = "需要管理员权限才能初始化运行环境，请右键以管理员身份运行启动器。";
                SetHint(msg, "error");
                return (false, msg);
            }

            if (IsGameRunning())
            {
                const string msg = "游戏已在运行中。";
                SetHint(msg, "warn");
                return (false, msg);
            }

            if (!IsMitmCaInstalled())
            {
                EmitLog("Launcher", "warn", "未检测到本地安全证书，正在自动生成并安装到受信任根证书存储区...");
                var caRes = await InstallMitmCaCoreAsync(ct);
                if (!caRes.Ok)
                {
                    SetHint($"安全证书未安装：{caRes.Message}", "error");
                    return caRes;
                }
            }

            await StopNgsServiceAsync(ct);

            var srv = await EnsureServerReadyCoreAsync(ct);
            if (!srv.Ok)
                return srv;

            var prx = await EnsureProxyReadyCoreAsync(Settings.OfflineMode, ct);
            if (!prx.Ok)
                return prx;

            SetBusy(true, "正在启动蔚蓝档案...");
            EmitLog("Launcher", "info", $"启动游戏：{Paths.GameExe}");

            var envOverrides = new Dictionary<string, string?>
            {
                ["SteamAppId"] = "3557620",
                ["SteamGameId"] = "3557620",
                ["NO_PROXY"] = "*",
                ["no_proxy"] = "*"
            };
            var removeProxyVars = new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" };
            var args = $"-steam -logFile \"{Paths.ClientLogPath}\"";

            var (proc, deElevated, launchDetail) = NativeProcessLauncher.LaunchGameClean(
                Paths.GameExe, args, Paths.GameDir, envOverrides, removeProxyVars);
            EmitLog("Launcher", deElevated ? "info" : "warn", launchDetail);
            if (proc == null)
            {
                const string msg = "无法启动游戏程序，请检查游戏目录是否完整。";
                SetHint(msg, "error");
                return (false, msg);
            }

            _gameProcess = proc;
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                EmitLog("Launcher", "info", $"游戏进程已退出 ({SafeExitCode(proc)})。");
                SetHint("游戏已退出，后台服务仍保持就绪，可随时重新进入。", "info");
                StateChanged?.Invoke();
            };

            SetHint("游戏已启动，可随时切换上方「辅助工具」进行调整。", "ok");
            return (true, "游戏已启动");
        }
        catch (Exception ex)
        {
            EmitLog("Launcher", "error", $"启动失败：{ex.Message}");
            SetHint($"启动失败：{ex.Message}", "error");
            return (false, ex.Message);
        }
        finally
        {
            SetBusy(false, "");
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public async Task<(bool Ok, string Message)> RestartServicesAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            if (IsGameRunning())
            {
                const string msg = "请先关闭正在运行的游戏，再重启后台服务。";
                SetHint(msg, "warn");
                return (false, msg);
            }

            await StopServicesCoreAsync(ct);
            var srv = await EnsureServerReadyCoreAsync(ct);
            if (!srv.Ok)
                return srv;

            var prx = await EnsureProxyReadyCoreAsync(Settings.OfflineMode, ct);
            if (!prx.Ok)
                return prx;

            SetHint("后台服务已重新启动并就绪。", "ok");
            return (true, "服务已重启");
        }
        finally
        {
            SetBusy(false, "");
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public async Task<(bool Ok, string Message)> StopServicesAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            await StopServicesCoreAsync(ct);
            SetHint("后台服务已停止，游戏文件已自动还原。", "info");
            return (true, "服务已停止");
        }
        finally
        {
            SetBusy(false, "");
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public async Task<(bool Ok, string Message)> InstallMitmCaAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            return await InstallMitmCaCoreAsync(ct);
        }
        finally
        {
            SetBusy(false, "");
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public async Task<(bool Ok, string Message)> RestoreClientBaselineAsync(CancellationToken ct = default)
    {
        await _opGate.WaitAsync(ct);
        try
        {
            if (IsGameRunning())
                return (false, "请先关闭游戏窗口再恢复原版文件。");

            if (await IsServerHealthyAsync(ct) || IsProxyRunning() || HostsManager.HasManagedBlock())
                await StopServicesCoreAsync(ct);

            SetBusy(true, "正在恢复原版游戏文件并校验完整性...");
            var backupDir = PortableDeploymentService.ResolveBestBackupDir(Paths.WorkspaceRoot);
            var result = await Task.Run(() => RestoreClientFilesFromBackup(backupDir, Paths.GameDir), ct);
            foreach (var line in result.LogLines)
                EmitLog("Restore", result.Ok ? "info" : "error", line);

            SetHint(result.Message, result.Ok ? "ok" : "error");
            return (result.Ok, result.Message);
        }
        finally
        {
            SetBusy(false, "");
            _opGate.Release();
            StateChanged?.Invoke();
        }
    }

    public static (bool Ok, string Message, List<string> LogLines) RestoreClientFilesFromBackup(string backupDir, string steamDir)
    {
        var logs = new List<string>();
        var manifestPath = Path.Combine(backupDir, "manifest.json");
        if (!File.Exists(manifestPath))
            return (false, "未找到原版备份清单，无法执行恢复。", logs);

        var entries = JsonSerializer.Deserialize<List<BackupManifestEntry>>(
            File.ReadAllText(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        if (entries.Count == 0)
            return (false, "原版备份清单为空。", logs);

        var restored = 0;
        foreach (var item in entries)
        {
            var src = Path.Combine(backupDir, item.RelativePath);
            var dst = Path.Combine(steamDir, item.RelativePath);
            if (!File.Exists(src))
            {
                logs.Add($"缺少备份文件：{item.RelativePath}");
                return (false, $"缺少备份文件：{item.RelativePath}", logs);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
            var actual = ComputeSha256Hex(dst);
            if (!string.Equals(actual, item.SHA256, StringComparison.OrdinalIgnoreCase))
            {
                logs.Add($"SHA-256 校验失败：{item.RelativePath} (expected {item.SHA256}, got {actual})");
                return (false, $"文件校验失败：{item.RelativePath}", logs);
            }
            logs.Add($"RESTORED OK: {item.RelativePath} ({actual[..12]}...)");
            restored++;
        }

        var sidecars = new[]
        {
            "GameAssembly.dll.shittim_steam_offline_patch.json",
            @"BlueArchive_Data\il2cpp_data\Metadata\global-metadata.dat.shittim_patch.json",
            @"BlueArchive_Data\Plugins\x86_64\gamescale.core.dll.shittim_native_ias_patch.json",
            @"BlueArchive_Data\Plugins\x86_64\grap64.dll.bak",
            @"BlueArchive_Data\Plugins\x86_64\steam_api64.dll.bak",
            "steam_appid.txt"
        };
        foreach (var sc in sidecars)
        {
            var p = Path.Combine(steamDir, sc);
            if (File.Exists(p))
            {
                File.Delete(p);
                logs.Add($"已清理残留文件：{sc}");
            }
        }
        var steamSettings = Path.Combine(steamDir, @"BlueArchive_Data\Plugins\x86_64\steam_settings");
        if (Directory.Exists(steamSettings))
        {
            Directory.Delete(steamSettings, recursive: true);
            logs.Add(@"已清理目录：BlueArchive_Data\Plugins\x86_64\steam_settings");
        }

        return (true, $"已恢复 {restored} 个原版游戏文件，完整性校验全部通过。", logs);
    }

    public static bool TrySyncStagingDirectory(string stagingDir, string serverDir, Action<string>? log = null)
    {
        if (!Directory.Exists(stagingDir))
            return false;

        var preserveDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Config", "Data", "Resources", "logs", "steam_emu" };
        var preserveFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "shittim.sqlite3", "grap64_stub.dll", "appsettings.json", "appsettings.Development.json" };

        foreach (var entry in Directory.EnumerateFileSystemEntries(stagingDir))
        {
            var name = Path.GetFileName(entry);
            var dest = Path.Combine(serverDir, name);
            if (Directory.Exists(entry))
            {
                if (!preserveDirs.Contains(name))
                    CopyDirectory(entry, dest);
            }
            else if (!preserveFiles.Contains(name))
            {
                File.Copy(entry, dest, overwrite: true);
            }
        }

        var stagedTrainer = Path.Combine(stagingDir, "Resources", "Trainer");
        if (Directory.Exists(stagedTrainer))
            CopyDirectory(stagedTrainer, Path.Combine(serverDir, "Resources", "Trainer"));

        var stagedDll = Path.Combine(stagingDir, "Shittim-Server.dll");
        var liveDll = Path.Combine(serverDir, "Shittim-Server.dll");
        if (File.Exists(stagedDll) &&
            !string.Equals(ComputeSha256Hex(stagedDll), ComputeSha256Hex(liveDll), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("暂存更新 Shittim-Server.dll 校验失败。");
        }

        Directory.Delete(stagingDir, recursive: true);
        log?.Invoke("已应用暂存的 Shittim-Server 更新并完成 SHA-256 校验。");
        return true;
    }

    private async Task<(bool Ok, string Message)> EnsureServerReadyCoreAsync(CancellationToken ct)
    {
        if (await IsServerHealthyAsync(ct))
        {
            EmitLog("Server", "info", "后台游戏服务已在线。");
            return (true, "后台服务已在线");
        }

        if (Directory.Exists(Paths.StagingDir))
        {
            SetBusy(true, "正在应用服务更新...");
            TrySyncStagingDirectory(Paths.StagingDir, Paths.ServerDir, m => EmitLog("Launcher", "info", m));
        }

        if (!Paths.GameFound)
        {
            const string msg = "未找到游戏目录，请点击主页或选单中的「更改目录」选择 BlueArchive.exe。";
            SetHint(msg, "warn");
            return (false, msg);
        }

        var syncRes = PortableDeploymentService.SyncServerConfigGameDir(Paths.ConfigJsonPath, Paths.GameDir);
        if (syncRes.Changed)
            EmitLog("Launcher", "info", syncRes.Message);

        var autoBak = PortableDeploymentService.EnsureAutoBaselineBackup(Paths.WorkspaceRoot, Paths.GameDir);
        if (autoBak.Created)
            EmitLog("Launcher", "info", autoBak.Message);

        if (!File.Exists(Paths.DotnetExe) || !File.Exists(Paths.ServerDll))
        {
            var msg = "缺少核心运行组件，请检查启动器目录。";
            SetHint(msg, "error");
            return (false, msg);
        }

        SetBusy(true, "正在启动游戏服务...");
        EmitLog("Server", "info", "后台启动游戏服务...");

        var psi = new ProcessStartInfo
        {
            FileName = Paths.DotnetExe,
            Arguments = "Shittim-Server.dll",
            WorkingDirectory = Paths.ServerDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["DOTNET_ROOT"] = Path.Combine(Paths.WorkspaceRoot, "tools", "dotnet");
        psi.Environment["SHITTIM_AUTO_MANAGE_STEAM_EMU"] = "true";
        psi.Environment["SHITTIM_CLIENT_GRAP64_STUB_PATH"] = Path.Combine(Paths.ServerDir, "grap64_stub.dll");
        psi.Environment["SHITTIM_CLIENT_STEAM_EMU_DLL_PATH"] = Path.Combine(Paths.ServerDir, "steam_emu", "steam_api64.dll");

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var isResourceBootstrap = false;
        var lastBootstrapProgressTicks = DateTime.UtcNow.Ticks;
        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;
            var clean = StripAnsi(e.Data);
            EmitLog("Server", InferLevel(clean), clean);

            if (clean.Contains("fetching new resources", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("Using original resources", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("Downloading ", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("Downloaded ", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("Extracting ", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("Extracted ", StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref isResourceBootstrap, true);
                Volatile.Write(ref lastBootstrapProgressTicks, DateTime.UtcNow.Ticks);
                if (clean.Contains("Extracting ", StringComparison.OrdinalIgnoreCase))
                {
                    SetBusy(true, "首次运行：正在解压游戏数据表，请稍候...");
                }
                else
                {
                    var pctIdx = clean.IndexOf('%');
                    if (pctIdx > 0)
                    {
                        var start = pctIdx - 1;
                        while (start > 0 && char.IsDigit(clean[start - 1]))
                            start--;
                        var pct = clean[start..(pctIdx + 1)];
                        SetBusy(true, $"首次运行：正在下载游戏数据表 ({pct})...");
                    }
                    else if (clean.Contains("Downloading ", StringComparison.OrdinalIgnoreCase))
                    {
                        SetBusy(true, "首次运行：正在下载游戏数据表，请稍候...");
                    }
                }
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                EmitLog("Server", "error", StripAnsi(e.Data));
        };
        proc.Exited += (_, _) =>
        {
            EmitLog("Server", "warn", $"Shittim-Server 进程已退出 (ExitCode={SafeExitCode(proc)})。");
            StateChanged?.Invoke();
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _serverProcess = proc;

        var startUtc = DateTime.UtcNow;
        var normalDeadline = startUtc.AddSeconds(60);
        var bootstrapHardDeadline = startUtc.AddMinutes(15);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                var msg = "后台服务启动异常，请打开「运行日志」查看详情。";
                SetHint(msg, "error");
                return (false, msg);
            }
            if (await IsServerHealthyAsync(ct))
            {
                EmitLog("Server", "info", "游戏服务已就绪。");
                return (true, "后台服务就绪");
            }

            var now = DateTime.UtcNow;
            if (Volatile.Read(ref isResourceBootstrap))
            {
                var lastProgress = new DateTime(Volatile.Read(ref lastBootstrapProgressTicks), DateTimeKind.Utc);
                if (now >= bootstrapHardDeadline || (now - lastProgress).TotalSeconds >= 120)
                    break;
            }
            else if (now >= normalDeadline)
            {
                break;
            }

            await Task.Delay(500, ct);
        }

        const string timeoutMsg = "后台服务启动超时，请打开「运行日志」查看详情。";
        SetHint(timeoutMsg, "error");
        return (false, timeoutMsg);
    }

    private async Task<(bool Ok, string Message)> EnsureProxyReadyCoreAsync(bool offlineMode, CancellationToken ct)
    {
        // Reuse healthy loopback reverse proxy if already listening on 127.0.0.2:{443,5000,5100} in the same mode
        if (IsProxyRunning() &&
            _proxyProcess != null &&
            !_proxyProcess.HasExited &&
            _lastProxyOfflineMode == offlineMode &&
            HostsManager.HasManagedBlock() &&
            await AreReversePortsReadyAsync(ct))
        {
            EmitLog("Proxy", "info", "本地网络组件已就绪。");
            return (true, "网络组件已就绪");
        }

        if (IsProxyRunning())
        {
            StopProxyProcesses();
            await Task.Delay(300, ct);
        }

        SetBusy(true, "正在初始化本地网络环境...");
        var hostsRes = HostsManager.Install();
        if (!hostsRes.Ok)
        {
            EmitLog("Proxy", "error", hostsRes.Message);
            const string hostsErr = "无法配置本地网络环境，请确认已使用管理员权限运行。";
            SetHint(hostsErr, "error");
            return (false, hostsErr);
        }
        EmitLog("Proxy", "info", hostsRes.Message);

        var includePort80 = CanBindLoopbackPort(HostsManager.LoopbackProxyIp, 80);
        var modeArgs = new StringBuilder();
        modeArgs.Append("--no-http2 -s redirect_server.py --set termlog_verbosity=warn --set connection_strategy=lazy --set keep_host_header=true");
        modeArgs.Append(" --mode reverse:http://127.0.0.3:5000@127.0.0.2:443");
        if (includePort80)
            modeArgs.Append(" --mode reverse:http://127.0.0.3:5000@127.0.0.2:80");
        modeArgs.Append(" --mode reverse:http://127.0.0.3:5000@127.0.0.2:5000");
        modeArgs.Append(" --mode reverse:http://127.0.0.3:5100@127.0.0.2:5100");

        SetBusy(true, "正在启动网络组件...");
        EmitLog("Proxy", "info", $"启动网络组件 (模式：{(offlineMode ? "纯离线" : "完整模式")})...");

        var psi = BuildMitmStartInfo(modeArgs.ToString(), Paths.RedirectDir, redirectInput: true);
        psi.Environment["SHITTIM_REVERSE_MODE"] = "1";
        if (offlineMode)
            psi.Environment["SHITTIM_OFFLINE_MODE"] = "1";
        else
            psi.Environment.Remove("SHITTIM_OFFLINE_MODE");
        foreach (var proxyVar in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
            psi.Environment.Remove(proxyVar);
        psi.Environment["SHITTIM_REDIRECT_LOG"] = Paths.RedirectLogPath;
        psi.Environment["PYTHONUNBUFFERED"] = "1";

        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            var clean = StripAnsi(e.Data);
            if (clean.Contains("[MITM_READY]", StringComparison.Ordinal))
                readyTcs.TrySetResult(true);
            EmitLog("Proxy", InferLevel(clean), clean);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                EmitLog("Proxy", "warn", StripAnsi(e.Data));
        };
        proc.Exited += (_, _) =>
        {
            readyTcs.TrySetResult(false);
            ClearTrackedProxyPid();
            EmitLog("Proxy", "warn", $"网络组件进程已退出 ({SafeExitCode(proc)})。");
            StateChanged?.Invoke();
        };

        proc.Start();
        SaveTrackedProxyPid(proc.Id);
        try { proc.StandardInput.Close(); } catch { }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _proxyProcess = proc;
        _lastProxyOfflineMode = offlineMode;

        // Wait deterministically for [MITM_READY] and live TCP accept on 127.0.0.2:{443,5000,5100}
        var portsReady = false;
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
                break;
            if (readyTcs.Task.IsCompleted && await AreReversePortsReadyAsync(ct))
            {
                portsReady = true;
                break;
            }
            await Task.Delay(200, ct);
        }

        if (proc.HasExited || !portsReady)
        {
            StopProxyProcesses();
            HostsManager.Remove();
            var msg = proc.HasExited
                ? "网络组件启动失败，已自动恢复网络设置，请打开「运行日志」查看详情。"
                : "等待网络组件就绪超时，已自动恢复网络设置，请检查端口占用情况。";
            SetHint(msg, "error");
            return (false, msg);
        }

        EmitLog("Proxy", "info", "网络组件已就绪。");
        return (true, "网络组件就绪");
    }

    private static bool CanBindLoopbackPort(string ip, int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Parse(ip), port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> AreReversePortsReadyAsync(CancellationToken ct)
    {
        foreach (var port in new[] { 443, 5000, 5100 })
        {
            try
            {
                using var client = new TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(400);
                await client.ConnectAsync(IPAddress.Parse(HostsManager.LoopbackProxyIp), port, timeoutCts.Token);
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    private async Task StopServicesCoreAsync(CancellationToken ct)
    {
        SetBusy(true, "正在停止后台服务并还原游戏文件...");

        // 1. Stop mitmproxy and immediately remove managed hosts block
        StopProxyProcesses();
        var hostsClean = HostsManager.Remove();
        if (hostsClean.Changed || !hostsClean.Ok)
            EmitLog("Proxy", hostsClean.Ok ? "info" : "warn", hostsClean.Message);

        // 2. Request graceful ASP.NET Core shutdown so hosted services run StopAsync() and restore binaries bit-for-bit
        var gracefulRequested = false;
        if (await IsServerHealthyAsync(ct))
        {
            try
            {
                using var resp = await _http.PostAsync(ShutdownUrl, content: null, ct);
                if (resp.IsSuccessStatusCode)
                {
                    gracefulRequested = true;
                    EmitLog("Server", "info", "已发送优雅停机信号 (/api/trainer/shutdown)，等待客户端补丁还原...");
                }
            }
            catch
            {
            }
        }

        if (gracefulRequested)
        {
            // Kestrel closes port 5000 BEFORE IHostedService.StopAsync() finishes restoring
            // GameAssembly.dll and global-metadata.dat. When we own _serverProcess, wait for
            // process exit instead of breaking as soon as port 5000 stops listening.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (_serverProcess != null)
                {
                    if (_serverProcess.HasExited)
                        break;
                }
                else if (!IsPort5000Listening())
                {
                    await Task.Delay(1500, ct);
                    break;
                }
                await Task.Delay(250, ct);
            }
        }

        if (_serverProcess != null && !_serverProcess.HasExited)
        {
            try
            {
                EmitLog("Server", "warn", "Shittim-Server 未在时限内退出，执行强制终止。");
                _serverProcess.Kill(entireProcessTree: true);
                _serverProcess.WaitForExit(3000);
            }
            catch
            {
            }
        }
        _serverProcess = null;

        // If an external older Shittim-Server without /shutdown still holds port 5000, terminate it cleanly
        if (IsPort5000Listening())
        {
            await KillPort5000OwnerAsync(ct);
        }
    }

    private void StopProxyProcesses()
    {
        if (_proxyProcess != null)
        {
            try
            {
                if (!_proxyProcess.HasExited)
                {
                    _proxyProcess.Kill(entireProcessTree: true);
                    _proxyProcess.WaitForExit(3000);
                }
            }
            catch
            {
            }
            _proxyProcess = null;
        }

        if (TryGetTrackedProxyProcess(out var tracked))
        {
            try
            {
                tracked.Kill(entireProcessTree: true);
                tracked.WaitForExit(3000);
            }
            catch
            {
            }
            finally
            {
                tracked.Dispose();
            }
        }
        ClearTrackedProxyPid();

        foreach (var name in new[] { "mitmdump", "mitmweb", "windows-redirector" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                finally { p.Dispose(); }
            }
        }
    }

    private ProcessStartInfo BuildMitmStartInfo(string mitmArgs, string workingDir, bool redirectInput, bool redirectOutputs = true)
    {
        var usePortable = File.Exists(Paths.PortablePythonExe) &&
                          File.Exists(Paths.MitmRunnerScript) &&
                          Directory.Exists(Paths.MitmSitePackages);
        var psi = new ProcessStartInfo
        {
            FileName = usePortable ? Paths.PortablePythonExe : Paths.MitmdumpExe,
            Arguments = usePortable ? $"-I \"{Paths.MitmRunnerScript}\" {mitmArgs}" : mitmArgs,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = redirectOutputs,
            RedirectStandardError = redirectOutputs
        };
        if (redirectOutputs)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
        }
        if (usePortable)
        {
            psi.Environment.Remove("PYTHONHOME");
            psi.Environment.Remove("PYTHONPATH");
            psi.Environment["PYTHONNOUSERSITE"] = "1";
        }
        return psi;
    }

    private async Task StopNgsServiceAsync(CancellationToken ct)
    {
        try
        {
            var (code, output) = await RunHiddenProcessAsync("sc.exe", "query NGS", Paths.WorkspaceRoot, ct);
            if (code == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                EmitLog("Launcher", "info", "检测到 Nexon Game Security (NGS) 服务运行中，正在静默停止...");
                await RunHiddenProcessAsync("sc.exe", "stop NGS", Paths.WorkspaceRoot, ct);
                await Task.Delay(500, ct);
            }
        }
        catch
        {
        }
    }

    private async Task<(bool Ok, string Message)> InstallMitmCaCoreAsync(CancellationToken ct)
    {
        SetBusy(true, "正在安装本地安全证书...");
        var certDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mitmproxy");
        var cerPath = Path.Combine(certDir, "mitmproxy-ca-cert.cer");

        if (!File.Exists(cerPath))
        {
            if (!Paths.HasPortableProxyRuntime)
                return (false, "缺少证书生成组件，请检查启动器目录。");

            var genPsi = BuildMitmStartInfo("-p 18089 --set termlog_verbosity=error", Paths.WorkspaceRoot, redirectInput: false, redirectOutputs: false);
            var gen = Process.Start(genPsi);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && !File.Exists(cerPath))
                await Task.Delay(250, ct);

            try
            {
                if (gen != null && !gen.HasExited)
                    gen.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            if (!File.Exists(cerPath))
                return (false, "未能生成本地安全证书文件。");
        }

        var args = IsElevated() ? $"-addstore Root \"{cerPath}\"" : $"-user -addstore Root \"{cerPath}\"";
        var (code, output) = await RunHiddenProcessAsync("certutil.exe", args, Paths.WorkspaceRoot, ct);
        if (code != 0)
        {
            EmitLog("Launcher", "error", $"证书安装返回异常 ({code})：{output.Trim()}");
            return (false, "本地安全证书安装失败，请尝试以管理员身份重试。");
        }

        EmitLog("Launcher", "info", $"本地安全证书已安装并受信任：{cerPath}");
        SetHint("本地安全证书已安装并受信任。", "ok");
        return (true, "安全证书安装成功");
    }

    private async Task KillPort5000OwnerAsync(CancellationToken ct)
    {
        var (_, outText) = await RunHiddenProcessAsync("netstat.exe", "-ano -p TCP", Paths.WorkspaceRoot, ct);
        foreach (var line in outText.Split('\n'))
        {
            if (!line.Contains(":5000 ", StringComparison.Ordinal) || !line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 5 && int.TryParse(parts[^1], out var pid) && pid > 4)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    EmitLog("Server", "warn", $"终止占用 5000 端口的旧进程 PID={pid} ({p.ProcessName})...");
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
                catch
                {
                }
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> RunHiddenProcessAsync(
        string fileName, string arguments, string workingDir, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        proc.Start();
        var stdOut = await proc.StandardOutput.ReadToEndAsync(ct);
        var stdErr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return (proc.ExitCode, stdOut + "\n" + stdErr);
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destinationDir, Path.GetFileName(dir)));
    }

    private static string ComputeSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    internal static string InferLevel(string line)
    {
        if (line.Contains(" ERR]", StringComparison.Ordinal) ||
            line.Contains(" FTL]", StringComparison.Ordinal) ||
            line.Contains("[ERR]", StringComparison.Ordinal) ||
            line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Traceback", StringComparison.Ordinal) ||
            line.Contains("handshake failed", StringComparison.OrdinalIgnoreCase))
            return "error";
        if (line.Contains(" WRN]", StringComparison.Ordinal) ||
            line.Contains("[WRN]", StringComparison.Ordinal) ||
            line.Contains("WARN:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("WARNING:", StringComparison.OrdinalIgnoreCase))
            return "warn";
        return "info";
    }

    private static string StripAnsi(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && text[i] is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z'))
                    i++;
                continue;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static int SafeExitCode(Process proc)
    {
        try { return proc.ExitCode; } catch { return -1; }
    }

    private void SetBusy(bool busy, string text)
    {
        _busy = busy;
        _busyText = text;
        StateChanged?.Invoke();
    }

    private void SetHint(string text, string kind)
    {
        _hintText = text;
        _hintKind = kind;
    }

    private void EmitLog(string source, string level, string message)
    {
        var entry = Logs.Append(source, level, message);
        try
        {
            lock (_logFileLock)
                File.AppendAllText(_launcherLogFile, $"[{entry.Time}] [{entry.Source}/{entry.Level}] {entry.Message}{Environment.NewLine}");
        }
        catch { }
        LogReceived?.Invoke(entry);
    }

    public void Dispose()
    {
        _http.Dispose();
        _opGate.Dispose();
    }
}
