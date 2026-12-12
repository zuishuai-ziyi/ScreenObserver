# ScreenObserver

Windows 屏幕记录工具：按可配置的时间计划录制屏幕画面与音频，分段存储为标准 MP4（fMP4，崩溃可播），可即时上传至 WebDAV 服务器异地留存，并配套独立配置工具调整各项设置。

> **合规与使用声明（重要，先读 [docs/compliance.md](docs/compliance.md)）**
> 本软件仅用于经过授权的设备。部署方需自行确保在设备所有者/使用者知情同意或法律授权的范围内使用（工作场所监控须遵守当地劳动法规与告知义务；对未成年人的监护使用须符合当地法律）。
> 本软件不提供、也不计划提供任何杀软规避或内核级隐藏能力；进程在任务管理器中可见是设计边界。

## 功能

- **捕获**：Windows Graphics Capture / Desktop Duplication / GDI 三级自动降级；主屏默认，可指定多显示器（每屏一轨）
- **音频**：系统输出环回 + 麦克风，两条独立 AAC 音轨，可分别开关
- **计划**：星期 + 具体日期 + 每日时间段组合规则；例外日期；键鼠空闲自动暂停（默认 3 分钟）；手动启停热键（默认 `Ctrl+Alt+Shift+F10`）
- **分段**：默认每 10 分钟一个 MP4 分段（fMP4），进程崩溃后已落盘分段仍可播放
- **上传**：WebDAV 分段即时上传，策略（即时/会话后/手动/关闭）运行期可切换；失败重试 + 指数退避；SQLite 持久队列断电不丢
- **隐身**：默认无窗口、无托盘、无开始菜单项、无卸载项；配置与 WebDAV 凭据 AES-GCM + DPAPI 加密；运行时标识安装时 `--identity <中性名>` 可整体伪装（D15）
- **配置**：内置 Reviewer.exe（独立配置编辑器：计划 / 显示器 / 上传 / 存储 / 采集 / 安全；改动自动写入并热加载到正在运行的录制主机）

## 快速开始（开发）

```powershell
# 前置：.NET 8 SDK
dotnet build

# 下载 FFmpeg（LGPL 构建）并改名为 nxenc.exe / nxprobe.exe
tools/fetch-ffmpeg.ps1 -InstallDir src/ScreenObserver.App/bin/Debug/net8.0-windows10.0.26100.0

# 运行设置宿主（首次运行引导设置主密码）
dotnet run --project src/ScreenObserver.App

# 配置工具（也可用主机托盘设置窗）
dotnet run --project src/Reviewer

# 测试
dotnet test
```

## 部署

发布与安装说明见 [docs/deploy.md](docs/deploy.md)；WebDAV 兼容性见 [docs/webdav-compat.md](docs/webdav-compat.md)；计划规则格式见 [docs/schedule-format.md](docs/schedule-format.md)。

## 架构一览

| 交付物 | 说明 |
|---|---|
| `ScreenObserver.exe`（安装时可改名） | 唯一常驻进程：捕获、编码、调度、上传、热键、设置 UI、气泡、守护 |
| `nxenc.exe` / `nxprobe.exe` | FFmpeg/FFprobe（LGPL 构建）改名二进制，负责编码/封装/缩略图/探测 |
| `Reviewer.exe` | 独立配置编辑器，编辑本地数据目录对应的配置（无播放功能） |
| `soctl.exe` | CLI：install/uninstall/status/ensure/doctor/password/queue |

## 许可证

- 代码：MIT
- FFmpeg：LGPL-2.1+（`tools/fetch-ffmpeg.ps1` 下载 BtbN LGPL 静态构建，软编回退 libopenh264，BSD-2，与 LGPL 兼容）
