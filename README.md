# SoftwareCrawler

English | [简体中文](README.zh.md)

A **Windows desktop application that automatically crawls vendor download pages and keeps local software installers up to date**: runs quietly in the notification area with built-in WebView2 crawling, dual-schedule automatic downloads, smart busy-state deferral, optional AI agent auto-fix for broken crawl recipes, and flexible portable/machine-local config storage.

**Download**: [Windows Installer (install.cmd)](https://github.com/tifish/SoftwareCrawler/releases/download/latest/install.cmd) | [Windows Portable (zip)](https://github.com/tifish/SoftwareCrawler/releases/download/latest/SoftwareCrawler-win-x64.zip)

## Key Features

### Scheduled Crawling & Quiet Tray Operation
- **Dual Built-in Schedules**: Runs in the system tray without Windows Task Scheduler — configure full-download times (`Download all at`, default `00:00 08:00 13:00 18:30`) and optional per-item `Frequent check` (every 10 minutes by default) for fast-moving releases. Downloads only when a newer version is detected.
- **Polite Background Execution**: Automatically skips background rounds while another download is active or when Windows reports you are busy (fullscreen, presentation, or Do Not Disturb).
- **On-Demand Browser Inspection & CLI**: Inspect the live crawling WebView2 window with **Show browser** / **Show DevTools**, toggle **Start with Windows** in Settings, or trigger one-shot runs via `SoftwareCrawler.exe --download-all --auto-close`.

### Automatic Failure Repair with AI Agents
- **Optional Unattended Auto-Fix**: Configure any `JeekTools.Agents` provider in **Settings → AI Agent** (built-in CLIs, T3 Code discovered custom CLI/ACP providers such as `Codex-GameBuddy` and `Nexus Antigravity`, or shared custom CLI/API/ACP providers in `%APPDATA%\JeekTools\Agents`, off by default), complete with dynamic model & reasoning-effort selection, fallback ordering, and configurable timeouts.
- **Built-in Safeguards**: 24-hour per-item cooldown (cleared on success), scheduled rounds paused while an agent runs (configurable timeout, default 120 minutes), and full session transcripts logged under `bin\Logs\AutoFix\`.

### Clean Config Separation, Auto-Updates & Debug MCP
- **Shared Recipes vs. Machine-Local State**: Ships crawl recipes in `Templates\Software.tab` (copied to `Config\Software.tab` on first release run and preserved across upgrades), while machine-specific toggles, download folders, and history stay in `%LOCALAPPDATA%\SoftwareCrawler\Config`. Switch between default, portable, and custom config directories in Settings.
- **Dual-Mirror Auto-Updates**: Checks and applies updates automatically from Tencent CNB and GitHub mirrors with SHA-256 verification. Requires the .NET 10 Desktop Runtime (`install.cmd` and `Setup.cmd` install it automatically if missing).

## Development & License

Requires the .NET 10 SDK.

```cmd
git clone --recurse-submodules https://github.com/tifish/SoftwareCrawler.git
cd SoftwareCrawler
Run.cmd
Build.cmd
```

See [docs/Requirements.md](docs/Requirements.md) and [docs/Architecture.md](docs/Architecture.md) for design details.

License: [Apache-2.0](LICENSE)
