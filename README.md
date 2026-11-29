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
│   └── extract_game_assets.ps1   # 从本机正版游戏提取启动器 CG 与图标（不随仓库分发）
├── Config.example.json           # 服务端配置模板
├── 启动蔚蓝档案.vbs               # 任意盘符通用无黑框启动入口
└── 其他电脑部署说明.txt           # 跨机便携迁移指南
```

---

## 从源码构建

### 环境要求
- Windows 10 / 11 (x64)
- .NET 10 SDK（`net10.0-windows`）
- Microsoft Edge WebView2 Runtime（Windows 11 默认内置）
- Python 3.13 + `mitmproxy`（用于本地回环转发脚本）
- 本地已安装 Steam 版《蔚蓝档案》（1.96.480345）

### 1. 从本机游戏提取官方 CG 与图标（可选但推荐）
本仓库不包含游戏官方版权 CG 与图标；构建启动器前运行一次即可从你本机游戏目录无损提取：

```powershell
powershell -ExecutionPolicy Bypass -File tools\extract_game_assets.ps1
```

### 2. 构建服务端与启动器
```powershell
# 构建并发布服务端
dotnet publish Shittim-Server\Shittim-Server\Shittim-Server.csproj -c Release -r win-x64 -o server_standalone

# 复制配置模板（启动器首次运行时会自动探测并写入 ClientInstallDirectory）
Copy-Item Config.example.json server_standalone\Config\Config.json

# 构建并发布桌面启动器
dotnet publish BlueArchiveLauncher\BlueArchiveLauncher.csproj -c Release -r win-x64 --self-contained true -o launcher_app
```

### 3. 启动
双击 `启动蔚蓝档案.vbs` 或运行 `launcher_app\BlueArchiveLauncher.exe`（需管理员权限以配置本地回环映射与安全证书）。

---

## 致谢
- 服务端核心协议与基础架构基于 [KiyoEditz/Shittim-Server](https://github.com/KiyoEditz/Shittim-Server)（`82332ea`）进行二次开发。
- 本项目仅供本地学习、研究与离线体验使用，不包含任何官方游戏本体、资源包或版权美术素材。
