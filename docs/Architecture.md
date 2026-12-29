# SoftwareCrawler 设计与机制

面向后续维护者（含 AI agent）的工程说明。只讲**设计意图与运行机制**，不逐行解释实现；具体代码以文中给出的文件为准。
**要做什么、为什么**见 [Requirements.md](Requirements.md)（需求与行为契约），本文只回答**怎么做到的**。
仓库约定、构建与调试流程见 [AGENTS.md](../AGENTS.md)，面向用户的安装说明见 [README.md](../README.md)。

## 1. 这个程序做什么

给定一份"软件清单"，每一项描述**怎么从官网页面走到下载链接**（XPath 点击序列或 JavaScript 片段），程序用内嵌的 WebView2 依次打开页面、执行这些步骤、拦截浏览器发起的下载，把安装包落到指定目录；文件没变就跳过，变了就替换、可选解压、可选执行钩子脚本。

两种使用形态：

- **交互式**：主窗口是一张可编辑的表格，一行一个软件，右键菜单可测试/下载/打开页面/编辑脚本。
- **常驻**：默认形态。窗口可以收进通知区域，程序自己按两套时间表跑（`DownloadScheduler`）；`--tray` 直接以隐藏窗口启动，开机启动项用的就是它。
- **无人值守（一次性）**：`SoftwareCrawler.exe --download-all --auto-close`，跑完就退。

技术栈：.NET 10 / Avalonia 12 / WebView2（`CoreWebView2Controller`），Windows 专用，非自包含发布（依赖桌面运行时）。

## 2. 解决方案结构

```
SoftwareCrawler.slnx
├── SoftwareCrawler/            Avalonia 主程序
├── JeekTools.NET/              共享库（git submodule，多个应用复用）
├── Tools/SoftwareCrawlerMcp/   stdio MCP 适配器，发布到 bin/SoftwareCrawlerMcp.exe，仅开发期使用
└── Tests/SoftwareCrawler.Tests/ xunit 测试，覆盖不依赖 UI 的逻辑
```

测试跑 `dotnet test Tests/SoftwareCrawler.Tests/SoftwareCrawler.Tests.csproj`，CI 在发布前会执行。因为测试项目引用主程序，构建会写 `bin/SoftwareCrawler.exe`，**跑之前要先停掉本 worktree 正在运行的实例**。目前覆盖三块最经不起回归的纯逻辑：`.tab` 的读写、设置的三方合并、定时判定。`.tab` 往返测试是按 `DataProperties` / `ExtraProperties` 遍历写的，新增字段会自动纳入覆盖。

主程序内部分层（依赖方向自上而下）：

| 层 | 文件 | 职责 |
| --- | --- | --- |
| 入口 | `Program.cs` | 命令行解析、日志、watcher、MCP、启动主窗体 |
| UI | `App.axaml` / `MainWindow.axaml(.cs)` / `SettingsWindow.axaml(.cs)` / `SearchWindow.axaml(.cs)` / `BrowserHostWindow.cs` | 主题与字体、表格绑定、菜单动作、设置对话框（复用 `JeekTools.Agents.Avalonia`）、查找、WebView2 宿主窗口 |
| 领域 | `SoftwareItem.cs` | 一个软件的配方、序列化，以及绑定到表格的运行状态 |
| 领域 | `DownloadBatch.cs` | 一批条目的顺序、重置、取消标志；不认识窗体 |
| 领域 | `ScriptEditSession.cs` | 脚本在临时 `.js` 文件与 1..5 槽之间的往返 |
| 领域 | `DownloadPipeline.cs` | 一次下载尝试的全过程；每次尝试新建一个实例 |
| 领域 | `SoftwareManager.cs` | 清单的加载/保存/合并/迁移 |
| 浏览器 | `BrowserObject.cs` | WebView2 封装，全局单例 `Browser` |
| 服务 | `Services/*` | 设置、配置监视、备份、自动更新、调试通道 |

`JeekTools.NET` 提供与业务无关的通用件：`SettingsStorage`（存储位置方案）、`JsonSettingsFile`（三方合并写入）、`SharedDataFile`（跨进程锁 + 原子写）、`LogManager`（ZLogger 封装）、`AutoUpdater`、`McpHost` + `McpPipeServer` + `ObjectGraph`（通用 MCP 宿主与命名管道传输）。**修改这些文件等于修改 submodule，会影响其它应用**。

两个 `global using static` 让单例随处可用，读代码时注意这些"凭空出现"的标识符：

- `Browser` → `BrowserObject.Browser`（`BrowserObject.cs:1`）
- `Settings` / `SettingsStore` → `SettingsSingletonContainer`（`Services/SettingsService.cs:1`）

## 3. 启动流程

`Program.Main`（`Program.cs:18`）顺序固定，后面的步骤依赖前面的结果：

1. 解析命令行：`--download-all` / `--auto-close` / `--force-close` / `--tray`。
2. 初始化日志（Debug 构建降到 `Debug` 级别）。
3. `SingleInstanceGuard.Acquire()` —— 同一可执行目录只允许一个实例，抢不到就记一行日志退出。
4. `ConfigChangeMonitor.Watch(活动 Config 目录, Debug 时额外监视 Templates 目录)`。
5. `DebugMcpServer.Start()` —— Release 构建里是空操作。
6. `mainForm.ConfigureResidentMode(resident: !downloadAll, startHidden: tray)` —— 普通启动都是常驻的，只有 `--download-all` 那趟是一次性的。
7. `Application.Run(mainForm)`。

**单实例**：同目录的两个实例共用 `Cache` 这一份 WebView2 profile，而 profile 认启动参数——别的进程用不同 `--proxy-server` 占着时，需要代理的条目连浏览器都建不起来（`0x8007139F`），夜里那批走代理的条目会全军覆没，不走代理的却毫发无损。占位用的是 `Cache\instance.lock`（`FileOptions.DeleteOnClose` 独占打开，内容是 pid）而不是互斥体：文件锁跨得过桌面会话与计划任务会话的边界，不需要 `Global\` 内核对象那份权限，进程一死锁就没了。交互式启动被挡下时会把已在跑的那个窗口提到前台，`--download-all` 则安静退出——无人值守时段弹个对话框会把计划任务永远挂在那儿。不同 worktree 各有各的 `bin`，互不影响。

初始化在 `MainWindow.InitializeAsync`：创建一个**独立的宿主窗口**（`BrowserHostWindow`）通过 HWND 承载原生 `CoreWebView2Controller`（爬取时可见的浏览器窗口不是主窗口的一部分），`Browser.Init` 完成后 `Reload()` 读清单绑定表格，然后启动更新检查定时器与调度器。

它**不能只挂在 `OnLoad` 上**：托盘启动的窗体从不显示，也就从不触发 Load，浏览器和调度器都建不起来。所以入口是幂等的 `EnsureInitializedAsync()`，`OnLoad` 和 `Application.Idle` 各调一次，谁先到算谁的。

`--download-all` 的执行时机在 `Application.Idle` 第一次触发时，且 `DownloadAll()` 内部会 `await _onLoadTaskCompletionSource.Task` 等浏览器就绪，因此不会与初始化竞态。

**隐藏启动的两个要点**（都在 `MainWindow.Resident.cs` 与 `App.axaml.cs`）：

- 常驻模式使用 `ShutdownMode.OnExplicitShutdown`，`--tray` 启动时不调用主窗口 `Show()`，直接通过 `Dispatcher.UIThread.Post` 触发 `EnsureInitializedAsync()` 完成初始化；查找主窗口一律走 `MainWindow.Current`。
- 浏览器宿主窗口在后台是**移到屏幕外**，不是 `Hide()`。Chromium 会节流它认为不可见的窗口的定时器和渲染，而页面就绪判定恰恰依赖脚本按正常速度跑完。`BrowserHostWindow` 关闭任务栏条目并设置 `ShowActivated = false`，后台跑的时候不会抢焦点。

**浏览器窗口的显示归主界面那个按钮管**（`MainWindow.Resident.cs`）：它是个开关，按当前状态在 "Show browser" 与 "Hide browser" 之间换标题，点一下把浏览器摆到屏幕上，再点一下挪回屏幕外。位置由两个条件相与决定：用户要不要看（`_browserWanted`）**且**主窗口在用。所以后台轮次绝不会在屏幕上支起一个浏览器，从托盘打开主窗口也不会顺带把它拽出来；收回托盘时它自己跟着退场，再打开时回到用户上次的选择。`_browserWanted` 的初值取决于启动方式：普通启动为真（保持配方维护者一直以来看得见浏览器的习惯），`--tray` 启动为假。

`BrowserHostWindow` **拦截用户关闭**：点它的 X 只是报一个 `HideRequested` 让主窗口把它挪走。真让它关掉会连 WebView2 一起销毁，本次会话后面所有下载都完了——加了 "Show browser" 这个入口之后，用户去点那个 X 的概率只会更高。

## 4. 爬取配方：SoftwareItem

一行清单就是一个 `SoftwareItem`。字段分成三组，**这个分组是整个配置体系的基础**：

- **`DataProperties`（配方，全机器共享，进版本库）**
  `Name` `WebPage` `DirectDownload` `XPathOrScript1..5` `Frames` `WaitSecondsBeforeClick` `StartDownloadTimeout` `FilePatternToDeleteBeforeDownload` `FilePatternToDeleteBeforeExtraction` `ExtractAfterDownload` `ExtractToRoot`
- **`ExtraProperties`（本机私有，不进版本库）**
  `Enabled` `DownloadDirectory` `DownloadDirectory2` `UseProxy` `FrequentCheck`
- **`[NonSerialized]` 运行时状态**：`Status` `Progress` `ErrorMessage`，通过 `INotifyPropertyChanged` 推给表格。setter 会检查当前 `SynchronizationContext`，必要时 `Post` 回 UI 线程，所以后台线程改状态是安全的。

关键语义：

- **XPath 还是脚本**：以 `//字母` 或 `(//字母` 开头视为 XPath（`DownloadPipeline.ClickAndTriggerDownload`），否则整段当 JavaScript 执行。
- **多步点击**：`XPathOrScript1..5` 按顺序执行，最后一步应触发下载。`Frames` 用反引号 `` ` `` 分隔，按下标与每一步对应，指定该步在哪个 iframe 里执行。
- **控制字符编码**：`.tab` 是制表符分隔的单行记录，换行以 `` `n ``、制表符以 `` `t `` 存储。属性里存的就是这个转义形式（表格显示的也是它），`GetXPathOrScripts()` / `SetXPathOrScripts()` 在编辑脚本时做还原与编码；`ToDataLine` 对**所有**字符串列再兜一次底，粘进单元格的制表符不会挪动后面的列。
- **`DirectDownload`**：跳过浏览器，直接用 `HttpClient` 拉 `WebPage`。为 SourceForge 这类"对自动化浏览器发 Cloudflare 挑战、对普通 HTTP 客户端放行"的站点准备；User-Agent 里保留 `Windows NT` 使 `latest/download` 之类链接解析到 Windows 版本。`github.com/.../releases/download/` 在一次发布挂了非常多资源时会由网关直接回 502/503/504（文件本身仍在）。只有这种 GitHub 发布资源链接、且只有这几个状态码，才会改走 API：`api.github.com/repos/.../releases/latest` 或 `/releases/tags/{tag}` 里同名资源的 `url`，带 `Accept: application/octet-stream`，跟随它到 CDN。其它地址和其它状态码不走这条路径。文件名含 `*` 或 `?` 时当作通配符（版本号写在文件名里、网关地址每次都会变的安装包）：不请求网关，直接在该发布的资源列表里找唯一名称匹配的一个，再走同一条 API 资源地址。一个都没有、或不止一个，都算失败。对端把连接掐掉时，同一次尝试里换一条连接再请求，最多三次，总时间仍受 `StartDownloadTimeout` 限制。这条连接不恢复 TLS 会话。这一项没开代理、但本机配了代理时，从第二次请求起改走那个代理：直连握手被掐掉后，同一条直连往往继续被掐掉。两类异常都算：握手重置（外层是 `The SSL connection could not be established`，最内层是 forcibly closed），以及读响应头时连接被关掉（外层是 `An error occurred while sending the request`，`HttpRequestError.Unknown`，最内层是 unexpected EOF）。高频检查不重试整项，而这一类断连通常下一次连接就消失，所以重试放在这一次请求里。GitHub API 的绕行条件不变。
- **`FinalDownloadDirectory`**：`DownloadDirectory` 为空时回退到 `Settings.DefaultDownloadDirectory`（再为空则系统下载目录）并追加以软件名命名的子目录。

## 5. 下载流水线

三层各管一件事：`DownloadBatch.RunAsync()` 管一批（顺序、开跑前统一 `ResetStatus`、取消标志），`SoftwareItem.Download()` 是重试外壳（含串行闸门），`DownloadPipeline.RunAsync()` 是一次完整尝试。

`DownloadBatch` 由 `MainWindow.DownloadBatch` 持有，但不引用任何 UI 类型——菜单、快捷键和调试工具驱动的是同一个实例，所以取消能落到当前那一项上，无论是谁起的头。窗口只补它独有的两件事（`RunBatchAsync`）：等初始化把浏览器建好，以及运行期间锁住菜单项。测试注入自己的下载委托，因此批量的顺序与取消语义能脱离浏览器验证（`Tests/SoftwareCrawler.Tests/DownloadBatchTests.cs`）。

`SoftwareItem.Download()` 是重试外壳（含串行闸门），`DownloadPipeline.RunAsync()` 是一次完整尝试——每次尝试新建一个 `DownloadPipeline`，那一趟的中间状态（建议文件名、大小、时间戳、目标路径、暂存路径）就是它的字段。其结果只有三种：`Succeeded` / `FailedAndRetry` / `FailedAndNoRetry`。重试次数来自 `Settings.DownloadRetryCount`，间隔 `DownloadRetryInterval` 秒。**只有可能是瞬时故障的错误才标记重试**（点击失败、脚本失败、超时、HTTP 非 2xx、字节数不足）；目录创建失败、文件名不合法、复制失败一律不重试。浏览器这条路在等下载开始时，若导航以 ConnectionReset、CannotConnect、Disconnected、ServerUnreachable、Timeout 或 HostNameNotResolved 结束，而这一项没开代理、本机却配了代理，就在同一次尝试里改走那个代理，重新打开页面再执行一次脚本。只回退一次，总等待仍受 `StartDownloadTimeout` 限制。ConnectionAborted 不触发：导航被下载接走时本来就会中止，Chromium 重试一次被重置的连接时也会报它。

文件传输超时是重试规则的例外：`DownloadTimeout` 默认 900 秒，浏览器等待以 `TimeoutException` 区分超时与用户取消；超时先取消浏览器传输，再清理暂存文件。HTTP 传输用同一时限并链接本项的取消令牌。两条路径均置运行时 `SoftwareItem.DownloadTimedOut`、返回 `FailedAndNoRetry`，让后续项继续。定时轮次沿用 `AutoFixService.OnRoundFinished`，手动批次结束时由 `OnTimeoutsFinished` 只提交超时项；成功清除冷却、取消不交接、同一项 24 小时冷却的规则不变。MCP `software_list` 显示超时标记，`auto_fix dispatch_timeouts` 可复测同一交接路径并用 `prompt` 覆盖 brief 做启动验证。

```mermaid
flowchart TD
    A[检查/创建下载目录] --> B{DirectDownload?}
    B -- 是 --> H[HttpClient 取 header]
    B -- 否 --> C[导航 about:blank → WebPage]
    C --> D[逐步等待加载 → 滚动 → 点击 / 执行脚本]
    D --> E[等待 DownloadStarting 事件]
    E --> F[OnBeginDownloadHandler 决策]
    H --> F
    F -->|文件类型不合法| X[失败, 不重试]
    F -->|与本地同一文件| S1[SameFileAlreadyDownloaded]
    F -->|testOnly| S2[HasUpdate]
    F -->|继续| G[下载 → 落盘 → 移动 → 解压 → 钩子]
```

几个必须知道的决策规则（都在 `DownloadPipeline.OnBeginDownloadHandler`）：

- **文件类型白名单**：可执行 `.exe .msi .vsix .msix`、压缩包 `.zip .rar .7z .gz .tgz`。其它一律判失败——这是"点错了链接、下到 HTML"的兜底。
- **"是不是同一个文件"**：优先比服务器给的大小；没有 `Content-Length` 时比服务器 `Last-Modified` 与本地文件修改时间（±2 秒）；两者都没有就当作需要下载。为让第二条成立，落盘后会用服务器时间戳回写文件的 `LastWriteTime`。浏览器在 `DownloadStarting` 时经常还没填上总字节，即便响应里有 `Content-Length`。这个 0 不是“服务器没给长度”：先用已经从这次响应里记下的**未压缩**长度（浏览器要了 gzip 时，响应里的长度是压缩后的，不能拿来和磁盘上的安装包比），还没有就对下载地址做一次不接受压缩的 HEAD，有了长度再比。只有长度始终未知才退回修改时间。否则服务器只改了修改时间、或只是压了一下传输，字节没变时，会把同一份文件重新下下来，传输一卡住就整项超时。
- **文件名会变的站点**（如 Epic Launcher）：靠 `FilePatternToDeleteBeforeDownload` 找到目录里的旧文件再比对。
- **旧版本清理的边界**：多个软件项共用一个下载目录是常规用法（7 个 JetBrains IDE 一个目录、每个 CUDA 版本一个目录），**靠模式本身区分彼此**——`FilePatternToDeleteBeforeDownload` 就是这个约定，程序不去猜别的项想要什么，各项之间也不产生关联。唯一的兜底是数量上限：单次匹配超过 10 个就整体放弃并记警告（`SelectOldVersions`），挡住把模式指向通用下载目录这类事故。在途的 `.partial` 永远不参与。
- **`testOnly`**：走完整个链路直到能判断"有没有更新"，随即取消下载，状态记为 `HasUpdate`。菜单里的 Test 和 MCP 的 `download_probe` 默认走这条路。

**两个下载目录，一个够用就干活**（`DownloadPipeline.ResolveDownloadDirectories`）：开跑前两个目录各探一次（`DownloadDirectoryAccess`，探不通的共享会被记为不可达、后续项直接快速失败）。两个都不通才判该项失败；只有一个不通就带着另一个继续，最终只落到那个可用的目录，并在错误信息列里留一句 `Skipped: ...`（该项仍算成功）——一台机器的共享掉线不该让另一份也拿不到。主目录不通时，第二目录**整份接管**：文件、元数据、下载历史、钩子脚本都以它为准（`_primaryDirectory` 就是这一轮的"目标目录"）。

落盘顺序（`DownloadPipeline.Succeeded()`）：**先下载到系统下载目录**，再按 `FilePatternToDeleteBeforeDownload` 清理目标目录旧文件，然后移动到 `FinalDownloadDirectory`（移动失败退化为复制——WebView2 的安全扫描可能仍锁着文件）。若配置了 `DownloadDirectory2` 再复制一份。两个目录各自独立地执行解压与钩子。

> **不要把在途文件写进目标目录。** 看上去可以省掉一次跨卷复制（3GB 的包写两遍确实肉疼），但**目标目录的性质是不确定的**：可能是 UNC 共享（边下边写等于每个写操作过网络，抖一下整个传输就没了），也可能正被同步工具监视（不完整的文件会被反复同步、中断的残留会传播到每台设备）。程序无法可靠判断这两种情况，而"只有完整文件才出现在目标目录"这一条对三种情况都成立。这个取舍试过一次并撤回了，别再试第二次。

扩展点：目标目录下若存在 `AfterDownload.cmd`/`.ps1` 或 `AfterExtract.cmd`/`.ps1`，会以文件路径为参数同步调用（`.cmd` 优先），并在子进程环境里放 `SOFTWARECRAWLER_EVENT`（`AfterDownload`/`AfterExtract`）、`SOFTWARECRAWLER_ITEM`（软件名）、`SOFTWARECRAWLER_FILE`（同第一个参数）、`SOFTWARECRAWLER_DIRECTORY`（下载目录）。用环境变量而不是再加一个参数位，是为了让按老约定写的脚本原样继续工作；脚本据此能只处理刚到的这一个文件，而不是把整个目录当成都该处理——比如上传脚本，清单里的另一个文件可能还没下载过，全量处理会把"文件不存在"算成失败。脚本限时 10 分钟、7-Zip 限时 30 分钟，超时或取消本项时连同子进程整棵杀掉并按失败处理——一个等不到结果的脚本（比如托盘程序不理会不带 `/F` 的 `taskkill`）否则会让整批永远停在这一项。解压用随程序附带的 `bin/7-Zip/7z.exe`，默认用 `x -r` 保留压缩包中的目录结构；只有配方显式设置 `ExtractToRoot` 时才用 `e -r` 展平到根目录，并清理空子目录。`.tar.gz`/`.tgz` 里套着一层 tar，7-Zip 一次只剥一层，所以要跑第二遍再删掉中间的 `.tar`——否则下载目录里会多出一个配方没要求保留的归档。若配置了 `FilePatternToDeleteBeforeExtraction`，解压前先按该模式删除目标目录顶层的旧文件——抽出的安装包文件名常带版本号，否则新旧会并存。每个下载完成的归档都会写入 `.softwarecrawler-download-metadata.json`（按软件名保存源 URL、文件名、大小和 `Last-Modified`）；一旦该项元数据存在，后续更新判断只比较元数据，不再比较保留在目录中的归档。归档在开启了 `ExtractAfterDownload` 并成功解压后删除（等 `AfterExtract` 跑完再删），与是否调用了脚本无关——要解压的配方要的是内容而不是归档。没开解压时，即使脚本成功也保留归档：脚本（上传、离线安装）往往还要用到归档本身。成功执行过解压或任一脚本后，元数据里记 `Processed`；同一版本再次遇到仍保留着的归档时，只有未标记 `Processed` 才重跑解压和脚本（之前某一步失败了），否则不再动它——不然保留归档会让脚本每轮都跑一遍。新版本下载时该标记重置。

这两类外部进程都**不显示控制台窗口、检查退出码、失败时把输出记进日志**（`RunProcessAsync`）。运行期间状态显示为 `Extracting` 或 `RunningEventScript`，成功后回到 `Downloaded`/`SameFileAlreadyDownloaded` 这个结束状态。失败即视为该项失败且不重试——文件已经在盘上，重下没有意义；错误信息以 `When Extracting:`/`When RunningEventScript:` 开头，能看出是哪一步。7-Zip 的退出码 1 是非致命警告，按成功处理，2 及以上才算失败。

取消：`DownloadBatch.Cancel()` 停下这一批并把请求转给当前项，`CancelDownload()` 置 `_hasCancelled`、取消 `CancellationToken` 并调 `Browser.Cancel()`；流水线中的等待循环都会检查这个标志，外部进程（事件脚本、7-Zip）则靠这个令牌被杀掉。`Browser.Cancel()` 在 `Init` 之前也可能被调到（启动途中点取消），所以它对未建好的 WebView2 是空操作。

### 5.1 定时：DownloadScheduler

`Services/DownloadScheduler.cs` 是系统计划任务的替代品。以前 `bin/AddDownloadEveryNight.cmd` 把 `--download-all --auto-close` 注册成每天四次的任务，现在时间表在程序里，脚本已删除。

**为什么必须搬进来**：常驻实例常年持有 `Cache\instance.lock`，外部计划任务起的第二个副本一定被 `SingleInstanceGuard` 挡下并安静退出。常驻和外部定时任务只能二选一。

两套时间表共用一个 Avalonia `DispatcherTimer`（30 秒 tick）和同一个 `MainWindow.DownloadBatch`：

| | 触发 | 覆盖范围 | 重试 |
| --- | --- | --- | --- |
| 全量 | `Settings.ScheduledDownloadTimes` 里的时刻 | 所有条目 | `Settings.DownloadRetryCount` |
| 高频 | 每 `Settings.FrequentCheckIntervalMinutes` 分钟 | `Enabled && FrequentCheck` 的条目 | 0 |

高频轮次**不重试**：下一轮几分钟后就来，对着已经挂掉的站点反复敲正是短间隔最不该干的事。

判定逻辑全在 `DownloadSchedulePlanner` 里，是纯日期运算、没有定时器也没有 UI，由 `Tests/SoftwareCrawler.Tests/DownloadScheduleTests.cs` 覆盖。要点：

- `MostRecentDue` 同时看今天和**昨天**的时刻。凌晨 00:30 时身后最近的时刻是昨天的 18:30，只看今天的话每天头几个小时永远轮不上。
- 判定是"最近一个已过的时刻 vs 上次跑完的时刻"，所以关机一个周末再开机只补跑**一趟**，不会把错过的每个时刻都重放一遍。
- `LastFullRun` 落在 `Config/ScheduleState.json`，跨重启保留——丢了就会每次重启重爬一遍。高频那个只在内存里，重启最多损失一轮。
- 首次启动把 `LastFullRun` 锚定到"最近一个已过的时刻"再落盘，所以装好程序不会立刻触发一趟全量。

**门禁**（`CanRunNow`）有三条，两种轮次一视同仁：已有批次在跑（下载严格串行、共用一个浏览器）、`UserPresence.IsBusy()`（`SHQueryUserNotificationState` 报告全屏 / 投影 / 勿扰），以及有 agent 会话在修上一轮的失败（见 5.2）。注意锁屏（`QUNS_NOT_PRESENT`）**不算忙**——那恰恰是最好的时机。

**主窗口开着不是条件**。曾经是（先是两种轮次都拦，后来只拦全量），结果是高频只在没人看的时候跑——你去看它的那一刻正是它不工作的那一刻。功能观察不到就没法被信任，所以这条整个去掉了。代价是：你开着窗口干活时，到点的全量会照跑并占住浏览器十几分钟；真要拦住它，用取消，或者把那个时刻从时间表里去掉。

**两套时间表对坏时机的反应相同：丢掉，不补跑。** 到期就推进各自的时间戳，不管这一趟跑没跑成，下一个时刻才是下一次机会。全量也一样——曾经是"延后"（`_lastFullRun` 不动、每个 tick 重问直到能跑），撤回了：那意味着一趟被挡下的全量会在几分钟后毫无预兆地复活，抢走浏览器十几分钟，而那时用户早已在干别的事了。

> **被跳过的全量不能把高频一起拖下水。** `TickAsync` 判完全量后**继续往下走**，不 `return`。曾经是 return 的，于是 18:30 的全量等用户关窗口一直等到 22:27，这四个小时里高频一次都没跑过——每个 tick 都在全量那个分支返回了。改成"跳过"以后这个窗口小多了，但只要两件事还在同一个 tick 里判，坑就还在，所以到期与否由 `GetDueRuns` 独立判定，并有测试盯着这条不变式。

`NoteSkip` 只在原因**变化**时记日志：一天 100 多轮，同一条原因重复几十遍会把日志淹掉。

后台运行时进程优先级压到 `BelowNormal`，窗口打开时恢复 `Normal`。注意这只管得住本进程，WebView2 是独立进程树，不继承。

### 5.2 失败轮次交给 agent：AutoFixService

定时轮次跑完后 `MainWindow.RunScheduledAsync` 调 `AutoFixService.OnRoundFinishedAsync`：成功的项清掉冷却，失败（`Status == Failed`）且 24 小时内没交过的项交给基于 `JeekTools.Agents` / `JeekTools.Agents.Windows` 的 `AgentCatalogService` 解析出的首选 Provider（`Settings.AutoFixAgentId`），不可用时按 `Settings.AutoFixFallbackAgents` 自动回退，并套用每个 Provider 独立的模型与推理强度（`Settings.AutoFixAgentModels`）及可配置超时（`Settings.AutoFixTimeoutMinutes`，默认 120 分钟）。Provider 来源统一合并内置 CLI、T3 Code 自动发现的自定义 CLI / ACP（如 `Codex-GameBuddy`、`Nexus Antigravity`）与共享配置目录 `%APPDATA%\JeekTools\Agents` 中的自定义 CLI / API / ACP，可通过设置中的「Manage Shared Providers...」直接打开公共库 `JeekTools.Agents.Avalonia.AgentConfigDialog` 增删改管理。取舍规则、候选回退链、各 CLI 命令行和说明文本都在纯函数 `AutoFixPlanner` 里，由 `AutoFixPlannerTests` 覆盖。

| 类型 / Agent | 执行方式 | Debug MCP 怎么接上 |
| --- | --- | --- |
| Claude CLI（含自定义实例） | `<exe> -p --dangerously-skip-permissions --mcp-config <repo>\.mcp.json [model/effort/extra] < prompt` | 显式传 `.mcp.json`：print 模式不会停下来问"要不要信任项目里的 server" |
| Codex CLI（含 T3 Code `codex_gamebuddy` 等） | `<exe> exec --dangerously-bypass-approvals-and-sandbox -C <repo> -c "mcp_servers.sc-debug.command='…'" [model/effort/extra] - < prompt` | Codex 只读自己的 `config.toml`，所以在命令行上临时注册，并注入 Provider 环境变量（如 `CODEX_HOME`） |
| Grok CLI | `<exe> --always-approve --cwd <repo> --prompt-file prompt [model/effort/extra]` | 自己会读项目的 `.mcp.json` |
| Antigravity CLI | `<exe> --dangerously-skip-permissions --disable-slash-commands --add-dir <dir> [extra] -p "Read and follow the instructions in <prompt>."` | 自己会读项目的 `.agents/mcp_config.json` |
| ACP / API Provider（如 `Nexus Antigravity`、自定义 ACP / OpenAI / Anthropic） | 通过 `JeekTools.Agents` 的 `AcpSession` / `ApiAgentSession` 进程内异步执行（`AutoApproveAll = true`，应用所选模型与推理强度） | 启动会话时自动挂载 `sc-debug` stdio MCP（`bin\SoftwareCrawlerMcp.exe`） |

工作目录是设置里的 `AutoFixRepository`，留空则取本副本所在的 checkout（Debug 构建就是这种情况），不是 git checkout 就不启动。旧版 `AutoFixAgent` 枚举配置在启动时自动迁移为 `AutoFixAgentId`。

**agent 必须活得过客户端**，这条决定了启动方式：它的测试回路要重建客户端，也就是杀掉启动它的那个实例，最后一步还要再重启一次。所以：

- 经 `cmd.exe /c "… > transcript 2>&1"` 启动，输出写文件而不是接管道——管道的读端在客户端里，客户端一死 agent 写输出就会出错。
- 正在跑的会话（pid + 进程启动时间，防 pid 复用）记在本机目录的 `AutoFixState.<instance id>.json`。按实例 id 分文件，因为所有 worktree 共用本机目录、各有各的 agent；被重启的客户端从同一目录起来、id 相同，读到它就知道 agent 还在干活。这个文件从没在别处放过，不需要登记进 `MachineDataMigration`。
- 启动它的那个实例监听 `Exited` 记下退出码；别的实例在门禁检查时发现进程没了才收尾。
- 剥掉 `CLAUDECODE`、`ANTIGRAVITY_*`、`AGY_*` 等环境变量：从 agent 会话里起的客户端会继承它们，Claude Code 看到会以为自己被嵌套而拒绝启动，Antigravity 宿主传入的会话/配置路径变量也会干扰子 `agy` 进程。

**重启客户端走 `bin/RestartClient.ps1`**：按可执行路径只停本目录那个实例、可选 `-Configuration` 重建（只有客户端就跑在仓库自己的 `bin` 里时才带——安装版靠自动更新拿代码）、再用 `Win32_Process.Create` 以 `--tray` 启动。经 WMI 创建，新进程的父进程是 `WmiPrvSE`，不在 agent 的进程树里：有的 CLI 退出时会清理自己的整棵树，直接 `start` 起来的客户端会被一起带走。构建失败也照样启动旧版本，客户端停着会漏掉每一轮。

**门禁**：会话期间 `DownloadScheduler.CanRunNow` 让两种轮次都让路——agent 正通过 Debug MCP 用同一个浏览器验证，而且马上要重启客户端。会话超过 2 小时视为卡死，结束它的进程树。这里不能用 `Process.Kill(entireProcessTree)`：agent 用 `Run.cmd` 起的测试客户端就在这棵树里，问话的很可能正是它。所以自己用 Toolhelp 快照遍历，跳过 `SoftwareCrawler.exe` 及其子树。

说明（`<stamp>-prompt.md`）和输出（`<stamp>-agent.log`）放在 `bin/Logs/AutoFix/`，保留 30 天。MCP `auto_fix` 能看状态与输出末尾、预览说明、手动启动（`prompt` 参数替换说明，用来只验证启动链路而不让 agent 真去改代码 push）、取消、清冷却。

## 6. 浏览器层（BrowserObject）

单例，包住一个 `WebView2`。设计上只暴露"爬取需要的动作"：`Load` / `Click` / `ProbeClickTarget` / `TryEvaluateJavascript` / `WaitForMainFrameLoadEnd` / `WaitForDownloaded` / `Cancel` / `ClearCookies` / `ShowDevTools`。

机制要点：

- **等待模型**：导航完成和下载完成各用一个 `TaskCompletionSource`，`PrepareLoadEvents()` 在每次动作前重建它们，`WithTimeout` 提供超时。所以"等待"永远不会跨动作串味。
- **"加载完"由四个信号合成**，见下节"页面就绪判定"：`DOMContentLoaded`（文档可脚本化，最早）、`NavigationCompleted`（load 事件，成功失败都算）、DevTools `Page.lifecycleEvent` 的 `networkAlmostIdle`（网络静默）、`SourceChanged` 且非新文档（原地替换）。
- **事件按导航编号过滤**：`NavigationStarting` 记下 `NavigationId`，`PrepareLoadEvents()` 把它清零；只有编号对得上的 `DOMContentLoaded` / `NavigationCompleted` 才算数。点击导航走时旧导航会以 `ConnectionAborted` 结束，不过滤的话那个中止会被当成"要等的页面加载好了"，下一步就跑在旧页面上。
- **启动参数**：关闭 SafeBrowsing 下载保护与下载气泡等 UI（`--safebrowsing-disable-download-protection` 等），否则自动下载会被拦。用户数据目录固定为**可执行文件目录**下的 `Cache`（不是当前工作目录——计划任务的 cwd 是 system32，那样会得到另一份 profile）。`--proxy-server` 来自本机 `Settings.Proxy`，但只在该条目的 `UseProxy`（`ExtraProperties`，默认关）为真时套上。这条参数在环境创建时定死，所以换条目导致有效代理变化时会拆掉 WebView2、等浏览器进程退出后再在同一 `Cache` 上重建环境——等的是建环境时记下的 `CoreWebView2.BrowserProcessId`，环境上的 `BrowserProcessExited` 对自己关掉的浏览器根本不触发，改之前每次切代理都白等满 10 秒超时。同一份 `Cache` 只容得下一组启动参数，别的进程用不同参数占着时新环境直接 `0x8007139F`，所以启动时用 `SingleInstanceGuard` 把同目录限成一个实例（见"单实例"）。`DirectDownload` 不重建浏览器，只决定 `HttpClient` 要不要 `WebProxy`。
- **弹窗**：`NewWindowRequested` 一律拦下，在当前窗口导航过去——爬取流程里不能出现第二个窗口。
- **取文件时间**：走 DevTools Protocol 订阅 `Network.responseReceived`，解析 `Last-Modified` 存进 `_lastRespondTime`，`DownloadStarting` 时作为 `DownloadItem.EndTime`。JSON 解析放到线程池，否则繁忙页面会把 UI 卡住。
- **下载拦截**：`DownloadStarting` 里设 `e.Handled = true` 抑制默认 UI，并把 `ResultFilePath` 改成流水线指定的路径；进度事件按 200ms 节流；文件名里的 ` (1)` 后缀会被去掉。
- **完成判定有两条路径**：`StateChanged == Completed`（正常路径，也是无 `Content-Length` 时唯一的路径）和"已收字节 == 总字节"（Edge 阻断状态变更时的兜底）。
- **iframe**：`FrameCreated` 时按名字登记 `CoreWebView2Frame`，脚本按 `Frames` 指定的名字投递到对应帧。

`DirectDownload` 分支复用了同一套 `DownloadItem` 与回调，因此**判重、进度、落盘逻辑对两种下载方式是同一份**。

### 页面就绪判定

每一步点击/执行脚本前的等待长什么样，是这一层最容易踩坑的地方，规则如下（`DownloadPipeline.ClickAndTriggerDownload`）：

1. **等加载**：`WaitForMainFrameLoadEnd` 在 `DOMContentLoaded` 或 `NavigationCompleted` 任一到来时结束，上限 `LoadPageEndTimeout`。失败的导航也算结束——只认成功会让"导航变成下载""导航被中止"白等满超时。若页面是被原地替换的（下面"同文档跳转"），则以"原地替换 + settled"结束。
2. **`WaitSecondsBeforeClick`**：只对配了值的项生效，是**下限**而不是每项都交的过路费（原先无条件 `+1` 秒）。
3. **XPath 步骤**：以 200ms 轮询 `ProbeClickTarget`，**只点一次**。预算取 `LoadPageEndTimeout` 剩余量与 `TryClickCount × TryClickInterval` 的较大者，超预算就尽力点一次。分两类：
   - `ReadyLink`（`<a>` 且 href 是真地址、且元素可见）：**立刻点**。跟随链接不依赖页面脚本，没什么可等的——大部分配方走这条，也是速度提升的来源。
   - 其它（`Ready` 的按钮/`span`，或 `Pending` 的 disabled、不可见、占位 href）：**等页面 settled 再点**。这类元素只有页面脚本让它工作才动得了。WPS 就栽在这：`//button[…'立即下载']` 在首屏 HTML 里就有，DOMContentLoaded 后 0.5 秒点下去毫无反应，白等 60 秒 `StartDownloadTimeout` 再靠整项重试兜住；等 settled 后点，一次就成，65 秒变 3.4 秒。

> **可见性判断排在 href 判断之前，别对调。** 试过对调：理由是"跟随真链接是浏览器自己的事，跟可见与否无关"，Android Studio 的下载链接确实藏在没打开的对话框里（`display:none`），隐藏着点也能触发下载，对调后它从 9–11 秒降到 5.6 秒。**但 TIM 冷缓存时会失败**：`office.qq.com` 的 `.exe` 链接一开始就在 DOM 里且 href 是真地址，隐藏状态下点它毫无反应，白等 60 秒 `StartDownloadTimeout` 再重试（实测冷缓存 65.2 秒，之后缓存命中的两次都是 0.7 秒——**夜间无人值守跑的恰恰是冷缓存**）。结论：**真链接但还隐藏着，通常说明页面还没把它装配好**，这时的 href 不可信。

> **别再试"检测处理器绑没绑"来省掉这个等待。** 试过：在文档创建时挂钩 `EventTarget.prototype.addEventListener`，把注册过 click 的节点记进 `WeakSet`，探测时沿祖先链查（覆盖事件委托），绑上就点。98 项确实快了约 40 秒（Evernote 11→5s、GPU-Z 14→5.7s），**但 WPS 又开始失败**。实测那个按钮从 0.5 秒起处理器就绑在它自己身上（不是委托），点了照样没反应——处理器在，它依赖的下载地址还没取回来。**"绑没绑"从 DOM 上看得见，"能不能用"看不见**，而后者才是我们要的条件。为一项失败换 8% 速度不值当。
4. **脚本步骤**：无从探测目标，改为等页面 settled 再执行，同样受预算约束。

**settled 的定义是 `IsPageSettled`：网络静默持续 ≥2 秒，或页面"自报家门"（load 事件 / 原地替换）已过去 ≥5 秒。** 阈值都不是随手取的：

- `networkAlmostIdle` 允许最多两个连接还开着，刚触发时懒加载的片段可能仍在路上，所以要求它**持续**一段时间。
- **load 事件本身不代表"能用了"**：GitHub 仓库页的 load 在 2.2 秒触发，而爬取要点的 releases 侧栏（`include-fragment` 懒加载）6.3 秒才出现——正好是网络静默的时刻。所以 load 只在"页面一直不静默"时兜底，并且要再宽限 5 秒。

静默信号有两个坑，踩过才发现，改动时别退回去：

- **`networkAlmostIdle` 一个页面会报很多次**，第一次往往落在加载早期的空档里（GitHub 首屏 HTML 到手后短暂安静，随后才去取懒加载面板）。所以计时锚点必须取**最近一次**上报，取第一次会让"静默 2 秒"在 2.9 秒就成立，脚本步骤跑在半成品页面上——sing-box 时好时坏的真正原因就是这个，不是网络。
- **CDP 生命周期事件送达有延迟**，`about:blank` 的静默事件经常在下一次导航开始之后才到。所以按 `loaderId` 过滤：`Page.frameNavigated` 记下当前文档的 loader，导航开始时清空（新文档还没提交），对不上的一律丢弃。

### 同文档跳转（GitHub turbo）

点击后 URL 变了却没有任何导航事件，等加载只能白等满超时。靠 `SourceChanged` 且 `IsNewDocument == false` 识别：这是这种页面唯一的"到货通知"，收到后重置静默计时（旧页面的安静说明不了新页面），并按上面的宽限期计入 settled；等加载的循环见到"原地替换 + settled"就跳出。

注意 **Chrome 对同文档跳转不保证再报一次 `networkAlmostIdle`**（实测有时报有时不报），所以那 5 秒宽限是这条路径的唯一下界，不能只靠静默。sing-box 因此从 71 秒降到 13–18 秒。

## 7. 配置与数据存储

这是本工程最容易改错的部分，多数机制都是为了回答同一个问题：**用户的数据和仓库里的模板如何共存，且任何一方都不会被悄悄覆盖。**

### 7.1 数据放在哪：共用的与本机的

数据按**是否跟着人走**分在两个目录里：**活动 Config 目录**（AppData / 便携 / 自定义，见 §8）放大家共用的东西，**本机 Config 目录**（恒为 `%LOCALAPPDATA%\SoftwareCrawler\Config`）放只对这台电脑成立的东西。判断标准很简单：换一台电脑还成不成立。启用了哪些项、下载到哪个盘、这台机器什么时候爬过——统统只对这台机器成立。

| 文件 | 目录 | 内容 | 版本控制 |
| --- | --- | --- | --- |
| `Templates/Software.tab` | 程序目录 | 爬取配方（`DataProperties`） | 入库，随发布包分发 |
| `Config/Software.tab` | 活动 | 正式版实际读写的清单 | 不入库（首次运行从模板复制） |
| `Config/settings.json` | 活动 | `RoamingAppSettings`（超时、主题……） | 不入库 |
| `LocalSettings.tab` | 本机 | 本机的 `Enabled`、下载目录与 `UseProxy`（`ExtraProperties`） | 不入库，**世上只有这一份** |
| `DownloadHistory.tab` | 本机 | 每项的"最后检查时间"与"当前文件时间"（`DownloadHistoryStore`） | 不入库，可再生（丢了只丢历史） |
| `ScheduleState.json` | 本机 | 上次全量跑完的时刻（`DownloadScheduler`） | 不入库，可再生（丢了多爬一趟） |
| `AutoFixState.<instance id>.json` | 本机 | 正在跑的 agent 会话、各项交出去的时间（`AutoFixService`） | 不入库，可再生（丢了只丢冷却） |
| `Config/settings.json` | 本机 | `MachineAppSettings`（存储位置、代理、默认下载目录） | 不入库 |

- **旧版本把本机三件放在活动目录**，`MachineDataMigration` 在启动时（读任何一个之前）把它们搬到本机目录：目标已存在就不动，搬之前先落一份每日备份。加新的本机文件要同时加进它的 `FileNames`，否则升级后那份数据就凭空空了。
- 便携模式因此**不再把这三件带走**：U 盘换台机器插上，配方和偏好照旧，启用状态和下载目录重新来过——那本来就是另一台机器的事。代价是同一台机器上的多个 worktree 现在**共用**这三份文件（各自的 `bin/Config` 只剩共用数据），两个实例同时写靠 §7.6 的外部改动合并兜住。
- **Debug 构建直接读写模板本身**（`SoftwareManager.cs:37`），所以开发时改配方即可提交；正式版永远不碰模板，升级只刷新模板，用户的 `Config/Software.tab` 不受影响（`SeedFromTemplate` 只在文件缺失时填补）。
- 清单的两个文件**按 `Name` 关联**，不是按行号，所以它们分处两个目录也没关系：增删行、拖动排序都不会让本机设置错位。

### 7.2 列格式

读写只认当前 `DataProperties` / `ExtraProperties` 列序。首行是表头，随后每行一条。`FromDataLine` 允许列数少于属性数：末尾新增的字段在旧行里取默认值。列序变了就直接改模板和代码，不再为旧列序保留第二套属性列表。

### 7.3 下载历史（DownloadHistory.tab）

界面上的 **Last checked** / **Last downloaded file time** 两列来自 `DownloadHistoryStore`，独立于清单的两个文件。理由是这两个时间既不是配方（不能进版本库污染所有人），也不该写进 `LocalSettings.tab`——那是不可再生的用户数据，不能每爬一次就重写一遍。

- **写入时机**：`LastChecked` 由 `SoftwareItem.Download` 在一轮**得出结论**时写一次（发现更新 / 下载完成 / 确认已是最新），失败不覆盖，重试也只写一次——否则站点挂了一周这一列还天天在跳，就没有诊断价值了。`LastDownloadedFileTime` 由 `DownloadPipeline.Succeeded` 在文件落到主下载目录后写，取服务器的 `Last-Modified`（拿不到才退回本地写入时间），所以它标的是**版本日期**而不是下载动作发生的时刻；`DownloadDirectory2` 的副本不再重复写。
- **落盘方式**：整份文件小，进程内缓存一份，改动后 500 ms 去抖写盘，关窗口时 `Flush()`。写入走临时文件加改名，`.tmp` 正是 `ConfigChangeMonitor` 忽略的扩展名。本机目录在进程生命周期内不会变，所以只读一次。
- **孤儿行**：没有条目认领的行原样写回，改名后再改回来历史还在。删了整份文件只是丢历史，下一轮爬取自己会补。

### 7.4 孤儿设置的保护

清单里没有、但 `LocalSettings.tab` 里有的行，会被记进 `_unclaimedLocalSettings` 并在保存时原样写回。理由：清单变短的原因往往是**临时性的**（另一半文件正被写、外部编辑中、误删了一行），而 `LocalSettings.tab` 没有版本库可回滚。真正要清掉它们得走菜单 **Clean up unused local settings**（或 MCP 的 `App.CleanUpLocalSettings()`），并且保存时会再次核对——期间"复活"的名字不会被写成两份。

### 7.5 写入的三道保险

1. **防抖**：`SoftwareManager.Save()` 合并 500ms 内的连续编辑；关窗和需要立刻落盘的地方调 `FlushAsync()` 绕过防抖。
2. **外部改动走合并**：`SaveCore` 写之前问 `ConfigChangeMonitor.HasExternalChange()`，发现文件在应用之外被改过，就重新读盘并把应用自己的改动折进去（`MergeWithDisk` → `ApplyLocalEdits`），而不是二选一丢掉一边。规则与 settings.json 的三方合并同构，以上次读写的内容为基准：应用没动过的行用磁盘上的值，动过的行用应用的值；应用增删的行同样生效，外部删掉的行不会复活。**顺序取磁盘的**——这是合并唯一保不住的东西，重新拖一下即可。合并失败才放弃保存。
3. **原子写 + 每日备份**：先写 `<name>.<pid>.<guid>.tmp` 再 `File.Move` 覆盖（`WriteLinesAtomic`）；写之前 `ConfigBackupService.BackupDaily` 把当天第一份原始内容复制到 `%LOCALAPPDATA%\SoftwareCrawler\Backups\yyyy-MM-dd\`，保留 30 天。备份**故意放在程序目录之外**——`bin/Config` 整体被 gitignore，放在旁边会被 `git clean -xfd` 一起清掉。

### 7.6 外部改动监视（ConfigChangeMonitor）

`FileSystemWatcher` 监视活动 Config 目录**和本机 Config 目录**（Debug 时另加 `Templates`）——`LocalSettings.tab` 搬走之后，只盯活动目录就再也看不见它被外部改动了。难点在于**区分"别人改的"和"自己写的"**：

- 每次应用读或写完文件，用 `MarkSelfWrite` 记下内容的 SHA256 **和写入开始时刻**。
- 事件先攒批：安静 10 秒才上报，最长 30 秒强制上报；`.tmp` 事件直接丢弃。
- 上报前逐个判定：哈希不同 → 外部改动；哈希相同但**事件时间早于本次写入开始时间** → 说明别人先改过、随后被应用覆盖了，同样上报（`IsExternalChange`，`ConfigChangeMonitor.cs:301`）。

上报后 `MainWindow.OnConfigChanged` 按文件名分派：`settings.json` → 重载 roaming 设置并即时重新应用主题；`Software.tab` / `LocalSettings.tab` → `Reload()` 重新绑定表格。

## 8. 设置体系

设置按**是否该跟人走**拆成两半（`Models/AppSettings.cs`）：

- `MachineAppSettings`：`StorageLocation` `CustomStoragePath` `Proxy` `ExternalJavascriptEditor` `DefaultDownloadDirectory`。永远存在 `%LOCALAPPDATA%\SoftwareCrawler\Config\settings.json`。
- `RoamingAppSettings`：各类超时/重试次数、主题、更新检查频率。存在**活动 Config 目录**的 `settings.json` 里，和软件清单同进退。
- `AppSettings` 是两者合并后的扁平视图，应用代码只用它。它**不持有值**，每个属性转发到 `Machine` 或 `Roaming` 对象，因此没有"合并/拆分/拷回"这类需要人工同步的映射代码；`SettingsService` 只负责加载、归一化（`Math.Clamp` 各种超时）和写回。加一个设置项 = 往两个存储类之一加属性 + 在扁平视图上加一行转发，漏了第二步会在调用点编译失败，而测试 `EveryStoredSettingIsReachableFromTheFlatView` 会直接指出来。

**存储位置**三选一（`StorageLocation`）：AppData（默认）/ 便携（可执行文件旁的 `Config`）/ 自定义目录。判定规则是：**只要可执行文件旁存在 `Config` 目录，就强制便携模式**，与保存的值无关。仓库里 `bin/Config/.gitkeep` 就是为此存在——每个 worktree 自带 `Config`，于是各自便携、互不干扰，不会共用一份 AppData 配置。设置窗口切换位置时会询问是否搬迁 `Config` 目录（`SettingsWindow.axaml.cs`）。

写入用 `JsonSettingsFile.TryMergeAndWrite` 做**三方合并**：以上次保存的快照为 baseline，只有"本次真正改动过的键"才覆盖盘上的值。这样多个实例并发保存不会互相抹掉。

## 9. UI 层要点

- 表格是 `DataGridView` + `BindingList<SoftwareItem>`，列由属性自动生成（`[Browsable(false)]` 的 `FinalDownloadDirectory` 因此不显示）。所有增删/排序都直接操作 `BindingList` 然后 `Save()`。
- 下载期间用 `DownloadUIDisabler`（`IDisposable`）统一禁用菜单、启用取消项，`using` 作用域结束自动恢复。
- 下载是**串行**的：全局只有一个浏览器和一组下载回调，两个下载同时跑会互相应答对方的事件。菜单本来就逐项 await，`SoftwareItem.Download()` 里的信号量（`DownloadGate`）负责挡住从别处发起的下载——调试工具、第二个菜单动作——不与之重叠。
- 表格的重新绑定由 `SoftwareManager.Reloaded` 事件驱动，而不是写在某个菜单处理器里：`Load()` 是把 `Items` 清空重填，绑定它的 `BindingList` 收不到任何通知，所以**任何**路径触发的重载都必须重新绑定，包括不经过 UI 的调试入口。
- 反射性能敏感处都做了退让：列宽只按 `DisplayedCells` 测量、查找放到线程池并防抖 150ms、高亮只重画变化的行。
- **外部编辑脚本**：右键 Edit script 会把 1..5 步脚本用 `\n// ``\n` 拼成一个 `.js` 临时文件，交给 `ExternalJavascriptEditor`（缺省 notepad）打开，确认后再按分隔符拆回去。这是编写爬取脚本的主要工作流。规则都在 `ScriptEditSession`：分隔符、临时文件名（软件名里的 `/` `:` 换成 `_`）、编辑器回退、以及读回时的 `Trim` 与 `\r\n`→`\n` 归一化——**少了归一化，用 CRLF 保存的编辑器光是打开一次就会改写配方**。窗体只留两个提问：临时文件还在时是重载还是覆盖，以及等用户编辑完；保存也由窗体调，会话本身不碰清单。调试通道的 `script_edit` 走的是同一个会话，因此这条路可以不弹框地自动化。

## 10. 调试通道：Debug MCP

用途：让 AI agent（或人）在程序**运行时**读写对象、看控件树、截图、跑单项爬取。

```
Claude Code ──stdio──> bin/SoftwareCrawlerMcp.exe ──命名管道 JSON-RPC──> 运行中的 Debug 实例
                                ↑ 用自身所在目录算出管道名
```

- **只有 Debug 构建监听**（`DebugMcpServer.ListeningEnabled`），但代码在所有配置下都编译，避免 `#if DEBUG` 造成两套行为。
- 传输是 **Windows 命名管道，不用 TCP 端口**：没有端口要分配和错开、不弹防火墙、名字固定可以写死在 `.mcp.json` 里，访问控制交给管道 ACL（当前用户 + SYSTEM）而不是 URL 里的 token。管道是全双工的，为将来服务端主动推送留了余地。
- 管道名由 `McpPipeNames` 生成：`SoftwareCrawler.Mcp.Debug.<instance id>`，instance id 是可执行目录规范化后 SHA256 的前 12 位。**这个文件被适配器工程 `Compile Include` 共享**，两端不可能对不上。
- 适配器 `bin/SoftwareCrawlerMcp.exe` 与程序同目录，因此某个副本只可能连到同目录的那个实例，多 worktree 天然隔离，不需要任何参数。程序没起来时它本地应答 `initialize` / `ping` / `tools/list`（握手不失败，客户端不会把 server 标成 failed），`tools/call` 返回可读的软报错；每次调用前检查连接，断了自动重连——**程序重启后 agent 会话不用重开**，这是 HTTP 方案做不到的。
- 适配器是**单文件发布**到 `bin`（`Build.cmd` / `Run.cmd` 里那一步是 `dotnet publish`）：runtimeconfig 被打进 exe，NetBeauty 就扫不到它。否则适配器会被打上主程序的 `libloader` 启动钩子，agent 会话期间它一直开着 `libloader.dll`，**主程序下一次构建就会失败**。
- 启动后仍写 `bin/debug-mcp.json`（管道名、pid、可执行路径、instance id、worktree 根、Config 根），但那只是给人排查用的记录，连接不再依赖它。
- 实例身份由 `DebugInstanceContext` 计算：InstanceId 同上，再从 `.git`（支持 worktree 的 `gitdir:` 标记）读分支与短 commit，拼成窗口标题后缀，肉眼即可分辨多开实例。
- 工具清单集中在 `DebugMcpContract.BuildToolList()`——**放在应用侧，适配器未启动应用时也能回答 `tools/list`**。通用工具 `describe` `get_value` `set_value` `invoke` `list_members` `read_logs` 来自 `McpHost` + `ObjectGraph`；应用工具为 `control_tree` `screenshot` `software_list` `download_probe` `download_batch` `script_edit` `page_state` `storage_info` `config_monitor` `schedule` `auto_fix`。`download_batch` 驱动的是菜单同一条路径（`run` / `cancel` / `status`，`wait: false` 用来先起后停），验取消和顺序靠它，验单个配方靠 `download_probe`。`page_state` 报当前 URL、load 事件 / 网络静默 / 原地替换各自过去了多久、是否 settled，带 `xpath` 时还报点击目标是 `ReadyLink` / `Ready` / `Pending` / `Missing`——"页面慢""XPath 不对""点了但没绑上处理器"就是靠它分开的。
- 对象路径根：`App`（聚合入口，还挂着 `FlushSoftwareList` / `ReloadSoftwareList` / `BackupConfigNow` / `CleanUpLocalSettings` 等动作）、`MainForm`、`Settings`、`SettingsStore`、`Browser`、`Software`。`#Name` 按名字深搜控件。
- 所有工具在 UI 线程上执行，带 15 秒超时；`download_probe` 特意只在 UI 线程上**启动**下载，随后在池线程 await，避免死锁。

**新增功能后，把可供验证的入口加进这套工具**是本仓库的既定规则（见 AGENTS.md）。

## 11. 日志、更新与发布

- **日志**：ZLogger 滚动文件，写在可执行目录的 `Logs/`，保留 7 天，`SoftwareCrawler.log` 是指向当前文件的硬链接别名。Debug 构建记到 `Debug` 级别。
- **版本号**：CI 用 `git rev-list --count HEAD` 作为主版本号（`123.0.0.0`），对外展示为 `v123`。本地构建恒为 `0.0.0.0`，UI 显示 `dev build`。
- **自动更新**：`AutoUpdateService` 接入 `JeekTools.Update`（`AppUpdateClient` + `SelfUpdateApplier`），并行查询腾讯 CNB 与 GitHub 固定 `latest` Release 的 `latest.json`，测速下载并校验 `SoftwareCrawler-win-x64.zip` 后，由新版 EXE 以 `--apply-update` 自替换并重启。**Debug 构建禁用更新**；启动时检查一次，之后按 `UpdateCheckFrequency` 定时。
- **发布**：`.github/workflows/build-and-release.yml` 在 push main 时覆盖 GitHub 与腾讯 CNB 的固定 `latest` Release（先传 `SoftwareCrawler-win-x64.zip` 与 `install.cmd`，再传 `latest.json`）；`.github/workflows/installer.yml` 负责 `install.cmd` 语法校验与独立同步。本地对应 `Build.cmd`（Release + NetBeauty，输出到 `bin`；无 ReadyToRun）。
- **安装**：根目录 `install.cmd`（CMD + PowerShell 5.1 单文件混合脚本）自动测速选源安装到 `%LOCALAPPDATA%\Programs\SoftwareCrawler`，创建开始菜单与桌面快捷方式，缺 .NET 10 桌面运行时则调 `bin/Setup.cmd`（内含提权 + `dotnet-install.ps1`）。安装过程不写注册表——程序唯一会写的是开机启动那个 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 值，见 `StartupService`，且只在用户显式开启时才写。

## 12. 关键不变式

改动时优先保住这些性质，它们各自对应过一次真实的故障：

1. **`Templates/Software.tab` 只装配方**；任何"这台机器的选择"都属于 `LocalSettings.tab`。往 `DataProperties` 里加本机相关字段会污染所有用户的版本库。
2. **两个 `.tab` 靠 `Name` 关联**，不得退回按行号对齐。
3. **不要覆盖被外部改过的配置文件**；宁可放弃本次保存，也不要吞掉用户在编辑器里的修改。
4. **`LocalSettings.tab` 无版本控制**：任何会重写它的改动都要先想清楚失败时怎么恢复（每日备份是最后一道防线）。测试涉及它时先备份。
5. **`bin/Config/` 必须存在**（靠 `.gitkeep`），它是便携模式的开关，也是多 worktree 各用一份共用配置的前提。
6. **本机数据只放本机目录**：换台电脑就不成立的东西（启用状态、下载目录、爬取历史、定时状态）不进活动 Config 目录，否则会跟着漫游或便携目录去到另一台机器上冒充那里的状态。新增这类文件要同时登记进 `MachineDataMigration.FileNames`。
7. **运行时文件直接在 `bin/` 下版本控制**，不要从源码目录复制过去（`bin/Templates`、`bin/7-Zip`、各 `.cmd`/`.ps1`）。
8. **下载判重依赖落盘时回写的文件时间戳**，改动落盘逻辑时别把 `SetLastWriteTime` 去掉。
9. **调试通道只应在 Debug 下监听**，且只连当前 worktree 的实例。
10. **同一个 `bin` 目录同时只跑一个实例**：`Cache` 这份 WebView2 profile 不允许两组不同的启动参数，第二个实例一开就会让需要代理的条目整批失败。
11. **定时归程序自己管**。常驻实例持着单实例锁，外部计划任务只会被挡下，别再往回搬。
12. **后台轮次不弹窗、不抢焦点**。常驻实例全天在用户机器上跑，一个对话框会挂住整条时间表（`ReportError` 就是为此存在的）。
13. **查主窗口用 `MainWindow.Current`**，不要依赖可见窗口列表——窗口收进托盘后就不在可见集合里了。

## 13. 常见改动的落点

| 想做的事 | 要动的地方 |
| --- | --- |
| 给配方加一个字段 | `SoftwareItem` 属性 + `DataProperties`；加在末尾时旧行靠"列数可少于属性数"取默认值。插到中间时同步改 `Templates/Software.tab` 的列序 |
| 加一个本机私有字段 | `SoftwareItem` 属性 + `ExtraProperties` |
| 加一个"爬取记录"字段 | `DownloadHistoryStore` 加一列 + `SoftwareItem` 加一个带 `NotifyOnUiThread` 的属性；别往两个 `.tab` 清单里加 |
| 加一个本机专属的文件 | 路径取 `SettingsService.MachineConfigRoot`，并把文件名登记进 `MachineDataMigration.FileNames` |
| 加一个设置项 | `MachineAppSettings` 或 `RoamingAppSettings` 二选一 + `AppSettings` 加一行转发（+ 需要范围限制就写进 `Normalize*`）→ `SettingsWindow` 加控件 |
| 支持一种新的下载方式 | 在 `DownloadPipeline` 里复用 `OnBeginDownloadHandler` / `Succeeded` 这条决策与落盘链路（`DirectDownload` 就是这么接的） |
| 加一个调试能力 | `DebugMcpServer.CreateHost()` 注册工具 + `DebugMcpContract.BuildToolList()` 声明 schema；简单读写优先挂到 `AppRoot` 上，用 `get_value`/`invoke` 直接触达 |
| 排查"配置被覆盖/没保存" | MCP `config_monitor`：watcher 是否存活、pending 事件、每个文件的基线哈希与 `externallyChanged`、备份清单 |
| 改定时规则 | 判定逻辑在 `DownloadSchedulePlanner`（纯函数，先加测试）；触发与门禁在 `DownloadScheduler`；跑哪一批在 `MainWindow.RunScheduledAsync` |
| 排查"定时没跑/跑了不该跑" | MCP `schedule`：两套时间表的上次与下次、高频覆盖哪些项、当前门禁判定，以及最后一次被挡下的原因 |
| 改"失败交给 agent"的规则或说明 | 取舍、命令行、说明文本在 `AutoFixPlanner`（纯函数，先加测试）；启动、会话追踪、超时在 `AutoFixService`；重启在 `bin/RestartClient.ps1` |
| 排查"agent 没起来/起了做了什么" | MCP `auto_fix`：设置、仓库、当前与上一次会话、输出末尾、冷却中的项；完整输出在 `bin/Logs/AutoFix/` |
