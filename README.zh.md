# SoftwareCrawler

[English](README.md) | 简体中文

面向 Windows 的 **自动软件安装包爬取与更新工具**：内置 WebView2 驱动网页抓取，常驻系统托盘按计划自动检查并下载新版软件安装包，支持忙时静默避让、可选 AI Agent 失败自动修复配方，以及共享配方与本机状态分离的配置存储。

**下载**：[Windows 一键安装 (install.cmd)](https://cnb.cool/tifish-dev/SoftwareCrawler/-/releases/download/latest/install.cmd) | [Windows 便携版 (zip)](https://cnb.cool/tifish-dev/SoftwareCrawler/-/releases/download/latest/SoftwareCrawler-win-x64.zip)

## 核心特色

### 定时下载与静默托盘常驻
- **双时间表自动调度**：程序常驻系统通知区域，无需注册 Windows 计划任务：
  - **全量下载**：在设置窗口的 `Download all at` 填写时刻（默认 `00:00 08:00 13:00 18:30`），到点检查所有启用项（留空则关闭；支持空格、逗号、分号分隔及 `9:00` 简写）。
  - **高频检查**：在软件列表勾选 `Frequent check`，默认每 10 分钟单独检查该项，适合发版频繁的少数软件。
  - 两者均仅在检测到新版本时下载。
- **不打扰工作**：已有下载进行中或系统处于全屏、投影、勿扰状态时自动跳过后台轮次，不补跑、不抢焦点。
- **可视化排查与命令行**：点击主界面 **Show browser** / **Show DevTools** 可随时查看抓取浏览器；左键单击托盘图标显示/隐藏主窗口，右键菜单退出；支持在设置中开启开机自启（唯一写入的注册表项 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`）；也支持命令行 `SoftwareCrawler.exe --download-all --auto-close` 单次执行。

### 失败自动修复（AI Agent）
- **可选无人值守修复**：在设置窗口的 **AI Agent** 标签页中接入统一的 `JeekTools.Agents` 体系（默认关闭），支持选择内置 CLI、T3 Code 自动发现的自定义 CLI/ACP（如 `Codex-GameBuddy`、`Nexus Antigravity`）以及 `%APPDATA%\JeekTools\Agents` 共享目录中的自定义 CLI/API/ACP Provider，并支持动态加载模型与推理强度、配置自动回退顺序与超时时间、跨应用共享管理 Provider。
- **安全护栏与留痕**：需要可用的 git 工作目录且对应 Agent 具备执行与 push 权限（无人值守全权限模式，开启前请确认接受）；同一项失败移交后 24 小时内不重复移交（成功即解除），Agent 运行期间暂停定时轮次（默认最长 120 分钟，可配置），完整记录保存于 `bin\Logs\AutoFix\`。

### 清晰的配置分层与双源自动更新
- **配方与本机状态解耦**：随包发布的 `Templates\Software.tab` 仅含爬取规则，正式版首次运行时复制为 `Config\Software.tab` 并由用户持有（升级不覆盖）；启用状态、下载目录、历史记录等本机数据保存在 `%LOCALAPPDATA%\SoftwareCrawler\Config`，按软件名关联，支持在设置中切换默认 / 便携 / 自定义配置目录。
- **双源自动更新与零残留卸载**：内置腾讯 CNB / GitHub 双源测速与 SHA-256 校验自动更新；缺少 .NET 10 桌面运行时由 `install.cmd` 或 `Setup.cmd` 自动安装；卸载只需关闭开机自启（如已开启）、退出程序并删除安装目录与快捷方式。

## 开发与许可

需要 .NET 10 SDK。

```cmd
git clone --recurse-submodules https://github.com/tifish/SoftwareCrawler.git
cd SoftwareCrawler
Run.cmd
Build.cmd
```

- `Run.cmd`：Debug 编译并启动；`Build.cmd`：Release 打包输出到 `bin`。
- 需求与架构说明见 [docs/Requirements.md](docs/Requirements.md) 和 [docs/Architecture.md](docs/Architecture.md)。

许可证：[Apache-2.0](LICENSE)
