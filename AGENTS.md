# SoftwareCrawler

- 这是一个自动爬取网页下载软件的应用。
- Requirements and behavior contracts: [docs/Requirements.md](docs/Requirements.md) — read before changing recipe fields, update detection, or config storage.
- Design and mechanisms: [docs/Architecture.md](docs/Architecture.md) — read before changing config storage, the download pipeline, or the debug channel.

## Layout

- `SoftwareCrawler/` — Avalonia 12 desktop app on Windows (`CoreWebView2Controller` drives crawling; uses `JeekTools.Agents.Avalonia` for shared AI provider configuration).
- `JeekTools.NET/` — shared library submodule.
- `Tools/SoftwareCrawlerMcp/` — stdio MCP adapter published to `bin/SoftwareCrawlerMcp.exe` (single-file so NetBeauty does not patch its runtimeconfig).
- `bin/` — build output plus version-controlled runtime files: `Templates/Software.tab` (crawl recipes), `7-Zip/`, and scripts.
- `bin/Config/` — shared user data (git-ignored apart from `.gitkeep`, which activates portable mode). Holds roaming `settings.json` and release `Software.tab`; Debug builds read/write `Templates/Software.tab` directly.
- `%LOCALAPPDATA%\SoftwareCrawler\Config\` — machine-local files: `settings.json`, `LocalSettings.tab`, `DownloadHistory.tab`, `ScheduleState.json`, and `AutoFixState.<instance id>.json`. New machine-local files must be registered in `MachineDataMigration`.
- `Tests/SoftwareCrawler.Tests/` — xUnit tests (`dotnet test Tests/SoftwareCrawler.Tests/SoftwareCrawler.Tests.csproj`; stop this worktree's running instance first).
- Scripts: `Run.cmd` (Debug build + launch), `Build.cmd` (Release ship into `bin\`), `bin/RestartClient.ps1` (stop, optionally rebuild, and relaunch in tray outside caller process tree).
- Auto-fix: `AutoFixService` hands failed rounds to an agent with briefs/transcripts in `bin/Logs/AutoFix/`.

## Debug MCP

- Only Debug builds listen (`DebugMcpServer.ListeningEnabled`), on `SoftwareCrawler.Mcp.Debug.<instance id>` via `bin\SoftwareCrawlerMcp.exe`.
- Register handlers in `DebugMcpServer` and schemas in `DebugMcpContract`.
- Standard tools: `describe`, `get_value`, `set_value`, `invoke`, `list_members`, `read_logs`.
- App tools: `control_tree`, `screenshot`, `software_list`, `download_probe`, `download_batch`, `script_edit`, `page_state`, `storage_info`, `config_monitor`, `schedule`, `auto_fix`.
- Object path roots: `App`, `MainForm` / `MainWindow`, `Settings`, `SettingsStore`, `Browser`, `Software` (`#Name` finds a control by name).
- `bin/debug-mcp.json` is kept for manual troubleshooting only. Because an open agent session locks `bin\SoftwareCrawlerMcp.exe`, `Run.cmd` treats adapter refresh failures as warnings.
