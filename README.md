# Blue Archive Desktop Launcher & Custom Server

基于开源项目 [KiyoEditz/Shittim-Server](https://github.com/KiyoEditz/Shittim-Server)（基线 `82332ea`）深度二次开发的《蔚蓝档案》Steam 1.96 本地服务端，搭配独立开发的 WPF + WebView2 游戏风格桌面启动器与内置沙勒辅助面板。

## 核心特性

### 1. 桌面启动器（`BlueArchiveLauncher/`）
- **游戏内沙勒风格 UI**：仿大厅 HUD 与「选单」双列立体图标弹窗，支持 `960×610` 至 `2K/4K` 全分辨率响应适配。
- **4 卡片无缝循环轮播**：支持自动轮播、悬停暂停、滚轮/箭头切换与 `4 → 1` 顺向无缝循环。
- **零弹窗后台托管**：内置无黑框启动服务、退出自动还原原版客户端补丁，支持纯离线模式与完整模式切换。
- **跨电脑便携部署**：
  - 自动读取 Windows 注册表与 Steam `libraryfolders.vdf` 探测游戏目录，支持手动更改并自动同步 `Config.json`；
  - 通过 `tools/run_mitmdump.py` 支持独立便携 Python 运行时，不依赖本机 Python/venv 路径；
  - 支持首次运行自动创建原版客户端基线备份与一键生成桌面快捷方式。

### 2. 服务端二开与沙勒辅助面板（`Shittim-Server/`）
- **内置 Web 辅助工具（`/trainer`）**：资源与无限开关、总力战/大决战/JFD/FRR 实时切赛季、往期活动与全期招募卡池上架、特殊/保证招募券与礼包直发邮箱、学生/物品搜索派发与指令终端。
- **1.96.480345 客户端适配与修复**：
  - 离线登录与付费商店直购回调适配、神名文字商店解除单次 20 上限、客户端资源完整性校验与 `sz.pak` 同步；
  - 邮箱领取与返回黑屏修复、神秘解放与专武升级防输入锁定修复、选择招募/三星保证招募与全卡池上架完善；
  - 纯回环反向代理模式（`redirect_server.py`），避免与常见代理软件 TUN/WinDivert 冲突。

---

## 目录结构

```text
.
├── BlueArchiveLauncher/          # WPF + WebView2 桌面启动器源码
├── Shittim-Server/               # 二开服务端源码、辅助面板、单元测试与回环反代脚本
├── tools/
│   ├── run_mitmdump.py           # 免 venv 路径依赖的便携网络组件入口
│   └── extract_game_assets.ps1   # 可选：从本机正版游戏重新提取/刷新启动器 CG 与图标
├── Config.example.json           # 服务端配置模板
├── 启动蔚蓝档案.vbs               # 任意盘符通用无黑框启动入口
└── 其他电脑部署说明.txt           # 跨机便携迁移指南
```

---

## 快速上手（普通玩家推荐）

无需安装 `.NET`、`Python` 或自行编译，直接下载绿色整合包即可开玩：

1. 前往本仓库 [Releases 页面](https://github.com/pululing/BlueArchive-Schale-Launcher/releases/latest) 下载最新的 `BlueArchive-Schale-Launcher-v1.0.0-win-x64.zip` 并解压到任意磁盘目录（支持中文路径）。
2. 确认本地已通过 Steam 安装对应版本《蔚蓝档案》（`1.96.480345`），且系统具备 Microsoft Edge WebView2（Windows 11 默认内置）。
3. 双击解压目录内的 `启动蔚蓝档案.vbs`（弹出管理员权限提示时点「是」），启动器会自动探测你的 Steam 游戏目录。
4. **首次启动**保持电脑联网并点击「开始游戏」，服务端会自动备份原版客户端并从官方 CDN 拉取数据表（约 358 MB，视网速需等待 1~3 分钟，启动器会实时显示进度）；拉取完成后，之后随时可在启动器切换「离线模式」纯脱机免开 Steam 游玩。

---

## 从源码构建

### 环境要求
- Windows 10 / 11 (x64)
- .NET 10 SDK（`net10.0-windows`）
- Microsoft Edge WebView2 Runtime（Windows 11 默认内置）
- Python 3.13 + `mitmproxy`（用于本地回环转发脚本）
- 本地已安装 Steam 版《蔚蓝档案》（1.96.480345）

> **说明**：仓库仅包含源码与启动器 UI 素材（含图标与轮播 CG），不含预编译产物与第三方二进制组件。若从源码构建并配合桌面启动器运行，除执行下方 `dotnet publish` 外，还需按当前启动器路径要求准备：
> - `tools/dotnet/dotnet.exe`（便携 .NET 10 运行时）
> - `tools/python313/python.exe` + `tools/mitm-venv/Lib/site-packages`（或 `tools/mitm-venv/Scripts/mitmdump.exe`）
> - `server_standalone/grap64_stub.dll`（NGS 桩模块）
> - `server_standalone/steam_emu/steam_api64.dll`（Goldberg Steam Emulator `gbe_fork` regular x64，仅脱机免开 Steam 启动必需）

### 1. 构建服务端与启动器
```powershell
# 构建并发布服务端
dotnet publish Shittim-Server\Shittim-Server\Shittim-Server.csproj -c Release -r win-x64 -o server_standalone

# 复制配置模板（启动器首次运行时会自动探测并写入 ClientInstallDirectory）
New-Item -ItemType Directory -Force server_standalone\Config | Out-Null
Copy-Item Config.example.json server_standalone\Config\Config.json

# 构建并发布桌面启动器
dotnet publish BlueArchiveLauncher\BlueArchiveLauncher.csproj -c Release -r win-x64 --self-contained true -o launcher_app
```

*(可选)* 如需从本机新版游戏客户端重新提取/替换启动器 CG 与图标，可运行：
```powershell
powershell -ExecutionPolicy Bypass -File tools\extract_game_assets.ps1
```

### 2. 首次启动与资源拉取
1. 双击 `启动蔚蓝档案.vbs` 或运行 `launcher_app\BlueArchiveLauncher.exe`（需管理员权限以配置本地回环映射与 `mitmproxy` 根证书）。
2. 首次启动需联网，服务端会自动从官方 CDN 拉取 `ExcelDB.db`、`Excel.zip` 等数据表到 `server_standalone/Resources/Downloaded/`；拉取完成后即可在启动器内切换「离线模式」纯脱机运行。

---

## 致谢
- 服务端核心协议与基础架构基于 [KiyoEditz/Shittim-Server](https://github.com/KiyoEditz/Shittim-Server)（`82332ea`）进行二次开发。
- 本项目仅供本地学习、研究与离线体验使用，不包含任何官方游戏本体或完整资源包。
