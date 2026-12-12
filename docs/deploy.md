# 部署指引（deploy.md）

## 系统要求

- Windows 11（推荐）或 Windows 10 21H2+，x64
- 无需预装 .NET 运行时（发布为自包含单目录）
- 目标盘空闲空间建议 ≥ 20 GB

## 发布包内容

```
ScreenObserver-win-x64/
  ScreenObserver.exe   常驻宿主（安装时按 --identity 改名）
  nxenc.exe            FFmpeg（LGPL 构建改名）
  nxprobe.exe          FFprobe（LGPL 构建改名）
  Reviewer.exe         独立配置编辑器（与设置窗同源页面）
  soctl.exe            管理命令行
  ffmpeg.lock.json     编码器二进制锁定记录（版本 + SHA-256）
```

## 安装

```powershell
# 默认安装（诚实命名，运行时标识为 ScreenObserver）
soctl install --source <发布包目录>

# 伪装为中性运行时标识（exe 文件名/数据目录/计划任务名/日志名/窗标题联动派生）
soctl install --source <发布包目录> --identity SomeNeutralName
```

安装动作：

1. 拷贝二进制至 `%LocalAppData%\{runtimeId}\bin\`，宿主改名 `{runtimeId}.exe`；
2. 注册计划任务 `{runtimeId}Sync`（登录时启动宿主）；
3. 注册守护任务 `{runtimeId}Sync-Health`（每 5 分钟运行宿主 `--ensure`，进程被结束 ≤5 分钟内拉起）；
4. 初始化 `device.json`（设备 GUID）与默认配置；首次唤出设置窗时引导设置主密码。

不注册开始菜单、桌面快捷方式、控制面板卸载项。

## 日常使用

- **唤出设置**：默认热键 `Ctrl+Alt+Shift+F9` → 输入主密码 → 设置窗（可改热键）
- **手动启停录制**：默认热键 `Ctrl+Alt+Shift+F10`（优先级高于计划）
- **改配置**：直接运行 `Reviewer.exe`（与主机设置窗同一套页面，改动热加载生效，需主密码）

## 卸载

```powershell
soctl uninstall            # 删除计划任务与 bin，保留数据
soctl uninstall --purge    # 同时清除 %LocalAppData%\{runtimeId}\ 全部数据
```

## 诊断

```powershell
soctl status     # 进程/任务/磁盘/队列概览
soctl doctor     # 自检报告：捕获探测、nxenc 探测、WebDAV 连通、磁盘水位
```
