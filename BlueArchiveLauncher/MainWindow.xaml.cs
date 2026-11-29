using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using BlueArchiveLauncher.Services;
using Microsoft.Web.WebView2.Core;

namespace BlueArchiveLauncher;

public partial class MainWindow : Window
{
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HT_CAPTION = 0x0002;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly LauncherEngine _engine;
    private readonly DispatcherTimer _pollTimer;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private string _activeTab = "home";
    private bool _closingConfirmed;
    private bool _closingInProgress;
    private bool _shellReady;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();
        try
        {
            var iconUri = new Uri("pack://application:,,,/Assets/BlueArchive.ico");
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconUri);
        }
        catch
        {
            // Optional icon when built from a fresh public clone before running extract_game_assets.ps1
        }
        _engine = new LauncherEngine();
        _engine.LogReceived += OnEngineLog;
        _engine.StateChanged += OnEngineStateChanged;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _pollTimer.Tick += async (_, _) => await PushStateAsync();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var dark = 0;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        var round = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

        // Adapt initial window size gracefully to small screens or high DPI scaling (e.g., 1366x768 or 1080p@150%)
        var work = SystemParameters.WorkArea;
        if (work.Width > 0 && work.Height > 0)
        {
            var maxInitW = Math.Max(MinWidth, work.Width - 32);
            var maxInitH = Math.Max(MinHeight, work.Height - 32);
            if (Width > maxInitW) Width = maxInitW;
            if (Height > maxInitH) Height = maxInitH;
            if (Left < work.Left || Left + Width > work.Right)
                Left = work.Left + Math.Max(0, (work.Width - Width) / 2);
            if (Top < work.Top || Top + Height > work.Bottom)
                Top = work.Top + Math.Max(0, (work.Height - Height) / 2);
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        RootGrid.Margin = WindowState == WindowState.Maximized
            ? new Thickness(7)
            : new Thickness(0);

        PostToShell(new { type = "windowState", maximized = WindowState == WindowState.Maximized });
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var userDataDir = Path.Combine(AppContext.BaseDirectory, "WebView2Data");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await ShellWebView.EnsureCoreWebView2Async(env);

            var core = ShellWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += OnShellMessageReceived;
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!string.IsNullOrWhiteSpace(args.Uri))
                    OpenUrlExternal(args.Uri);
            };

            var uiDir = Path.Combine(AppContext.BaseDirectory, "UI");
            core.SetVirtualHostNameToFolderMapping(
                "launcher.local", uiDir, CoreWebView2HostResourceAccessKind.Allow);

            core.NavigationCompleted += async (_, _) =>
            {
                _shellReady = true;
                BootOverlay.Visibility = Visibility.Collapsed;
                await PushInitialDataAsync();
                _pollTimer.Start();
            };

            // Use http://launcher.local so embedding http://127.0.0.1:5000/trainer in an iframe has zero mixed-content restriction.
            core.Navigate("http://launcher.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"无法初始化界面组件：{ex.Message}\n请确认系统已安装 Microsoft Edge WebView2 运行环境。",
                "蔚蓝档案",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    private async Task PushInitialDataAsync()
    {
        PostToShell(new { type = "windowState", maximized = WindowState == WindowState.Maximized });
        PostToShell(new { type = "logs", items = _engine.Logs.Snapshot() });
        await PushStateAsync();
    }

    private async Task PushStateAsync()
    {
        if (!_shellReady)
            return;
        try
        {
            var snap = await _engine.GetSnapshotAsync(_lifetimeCts.Token);
            PostToShell(new { type = "state", payload = snap });
        }
        catch
        {
        }
    }

    private void OnEngineLog(LogEntry entry)
    {
        Dispatcher.BeginInvoke(() => PostToShell(new { type = "log", payload = entry }));
    }

    private void OnEngineStateChanged()
    {
        Dispatcher.BeginInvoke(async () => await PushStateAsync());
    }

    private async void OnShellMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var act) ? act.GetString() ?? "" : "";

            switch (action)
            {
                case "window.drag":
                    if (WindowState == WindowState.Maximized)
                    {
                        var pos = System.Windows.Input.Mouse.GetPosition(this);
                        var ratio = ActualWidth > 0 ? pos.X / ActualWidth : 0.5;
                        var screenPos = PointToScreen(pos);
                        WindowState = WindowState.Normal;
                        Left = screenPos.X - Width * ratio;
                        Top = Math.Max(0, screenPos.Y - 20);
                    }
                    ReleaseCapture();
                    SendMessage(new WindowInteropHelper(this).Handle, WM_NCLBUTTONDOWN, (IntPtr)HT_CAPTION, IntPtr.Zero);
                    break;

                case "window.minimize":
                    WindowState = WindowState.Minimized;
                    break;

                case "window.toggleMaximize":
                    WindowState = WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                    break;

                case "window.close":
                    Close();
                    break;

                case "tab.switch":
                {
                    var tab = root.TryGetProperty("tab", out var t) ? t.GetString() ?? "home" : "home";
                    await SwitchTabAsync(tab);
                    break;
                }

                case "action.launchGame":
                {
                    var res = await _engine.LaunchGameAsync(_lifetimeCts.Token);
                    PostToast(res.Ok ? "ok" : "error", res.Message);
                    break;
                }

                case "action.startServerOnly":
                {
                    var res = await _engine.EnsureServerReadyAsync(_lifetimeCts.Token);
                    PostToast(res.Ok ? "ok" : "error", res.Message);
                    break;
                }

                case "action.restartServices":
                {
                    var res = await _engine.RestartServicesAsync(_lifetimeCts.Token);
                    if (res.Ok && _activeTab == "trainer")
                        PostToShell(new { type = "trainerReload", url = "http://127.0.0.1:5000/trainer" });
                    PostToast(res.Ok ? "ok" : "error", res.Message);
                    break;
                }

                case "action.stopServices":
                {
                    if (_engine.IsGameRunning())
                    {
                        PostToast("warn", "游戏正在运行中，请先关闭游戏窗口再停止服务。");
                        break;
                    }
                    var res = await _engine.StopServicesAsync(_lifetimeCts.Token);
                    if (_activeTab == "trainer")
                        await SwitchTabAsync("home");
                    PostToast(res.Ok ? "ok" : "error", res.Message);
                    break;
                }

                case "action.openTrainerExternal":
                {
                    var ready = await _engine.EnsureServerReadyAsync(_lifetimeCts.Token);
                    if (!ready.Ok)
                    {
                        PostToast("error", ready.Message);
                        break;
                    }
                    OpenUrlExternal("http://127.0.0.1:5000/trainer");
                    break;
                }

                case "action.reloadTrainer":
                {
                    var ready = await _engine.EnsureServerReadyAsync(_lifetimeCts.Token);
                    if (!ready.Ok)
                    {
                        PostToast("error", ready.Message);
                        break;
                    }
                    PostToShell(new { type = "trainerReload", url = "http://127.0.0.1:5000/trainer" });
                    break;
                }

                case "action.installCa":
                {
                    var res = await _engine.InstallMitmCaAsync(_lifetimeCts.Token);
                    PostToast(res.Ok ? "ok" : "error", res.Message);
                    break;
                }

                case "action.restoreClient":
                {
                    var res = await _engine.RestoreClientBaselineAsync(_lifetimeCts.Token);
                    PostToast(res.Ok ? "ok" : "error", res.Message);
                    break;
                }

                case "action.browseGameDir":
                {
                    var dlg = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = "选择蔚蓝档案游戏主程序 (BlueArchive.exe)",
                        Filter = "蔚蓝档案主程序 (BlueArchive.exe)|BlueArchive.exe|可执行文件 (*.exe)|*.exe",
                        CheckFileExists = true,
                        InitialDirectory = Directory.Exists(_engine.Paths.GameDir)
                            ? _engine.Paths.GameDir
                            : Environment.GetFolderPath(Environment.SpecialFolder.MyComputer)
                    };
                    if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
                    {
                        var res = await _engine.SetGameDirectoryAsync(dlg.FileName, _lifetimeCts.Token);
                        PostToast(res.Ok ? "ok" : "warn", res.Message);
                    }
                    break;
                }

                case "action.autoDetectGameDir":
                {
                    var res = await _engine.AutoDetectGameDirectoryAsync(_lifetimeCts.Token);
                    PostToast(res.Ok ? "ok" : "warn", res.Message);
                    break;
                }

                case "action.createDesktopShortcut":
                {
                    var res = _engine.CreateDesktopShortcut();
                    PostToast(res.Ok ? "ok" : "warn", res.Message);
                    break;
                }

                case "action.openFolder":
                {
                    var target = root.TryGetProperty("target", out var tg) ? tg.GetString() ?? "" : "";
                    var path = target switch
                    {
                        "game" => _engine.Paths.GameDir,
                        "logs" => Path.Combine(_engine.Paths.ServerDir, "logs"),
                        "workspace" => _engine.Paths.WorkspaceRoot,
                        _ => _engine.Paths.WorkspaceRoot
                    };
                    if (Directory.Exists(path))
                        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
                    else
                        PostToast("warn", $"目录不存在：{path}");
                    break;
                }

                case "action.clearLogs":
                    _engine.Logs.Clear();
                    PostToShell(new { type = "logs", items = Array.Empty<LogEntry>() });
                    break;

                case "settings.update":
                {
                    bool? offline = root.TryGetProperty("offlineMode", out var om) && om.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? om.GetBoolean() : null;
                    bool? autoStop = root.TryGetProperty("autoStopOnExit", out var aso) && aso.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? aso.GetBoolean() : null;
                    _engine.UpdateSettings(offline, autoStop);
                    break;
                }

                case "state.refresh":
                    await PushStateAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            PostToast("error", $"操作异常：{ex.Message}");
        }
    }

    private async Task SwitchTabAsync(string tab)
    {
        if (tab == "trainer")
        {
            var healthy = await _engine.IsServerHealthyAsync(_lifetimeCts.Token);
            if (!healthy)
            {
                PostToast("info", "正在准备沙勒辅助面板...");
                var res = await _engine.EnsureServerReadyAsync(_lifetimeCts.Token);
                if (!res.Ok)
                {
                    PostToast("error", res.Message);
                    PostToShell(new { type = "tabChanged", tab = _activeTab });
                    return;
                }
            }

            _activeTab = "trainer";
            PostToShell(new { type = "tabChanged", tab = "trainer", trainerUrl = "http://127.0.0.1:5000/trainer" });
            return;
        }

        _activeTab = tab;
        PostToShell(new { type = "tabChanged", tab });
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closingConfirmed)
            return;

        if (_closingInProgress)
        {
            e.Cancel = true;
            return;
        }

        if (_engine.IsGameRunning())
        {
            var answer = MessageBox.Show(
                "游戏正在运行中。\n关闭启动器窗口将保留后台服务，不会影响当前游戏。\n\n是否继续关闭启动器窗口？（选「否」返回）",
                "蔚蓝档案",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _closingConfirmed = true;
            CleanupResources();
            return;
        }

        // Cancel synchronously BEFORE any await so WPF waits for graceful server shutdown and patch restoration.
        if (_engine.Settings.AutoStopOnExit && (_engine.HasRunningServicesSync()))
        {
            e.Cancel = true;
            _closingInProgress = true;
            _activeTab = "home";
            PostToShell(new { type = "tabChanged", tab = "home" });
            _ = ShutdownAndCloseAsync();
            return;
        }

        _closingConfirmed = true;
        CleanupResources();
    }

    private async Task ShutdownAndCloseAsync()
    {
        try
        {
            await _engine.StopServicesAsync();
        }
        finally
        {
            _closingConfirmed = true;
            CleanupResources();
            Dispatcher.Invoke(Close);
        }
    }

    private void CleanupResources()
    {
        _pollTimer.Stop();
        _lifetimeCts.Cancel();
        _engine.Dispose();
    }

    private void PostToast(string kind, string message)
    {
        PostToShell(new { type = "toast", kind, message });
    }

    private void PostToShell(object payload)
    {
        if (!_shellReady || ShellWebView.CoreWebView2 == null)
            return;
        try
        {
            ShellWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOpts));
        }
        catch
        {
        }
    }

    private static void OpenUrlExternal(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
        }
    }
}
