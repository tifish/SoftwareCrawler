using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JeekTools;
using JeekTools.Agents;
using JeekTools.Agents.Acp;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Models;
using ZLogger;

namespace SoftwareCrawler.Services;

/// <summary>What a request to start an agent came to.</summary>
public sealed record AutoFixOutcome(bool Launched, string Message);

/// <summary>
/// Hands the failures of an automatic round to a configured JeekTools AI agent provider
/// (built-in CLI, T3 Code CLI/ACP, or shared custom CLI / ACP / API provider), which
/// diagnoses them, fixes the recipe or the code, pushes, and restarts the client.
///
/// CLI agents are started through cmd.exe with output redirected to a file so they outlive
/// this process across rebuild/restart loops; ACP and API providers run via JeekTools
/// <see cref="IAgentAcpSession"/> with <c>AutoApproveAll = true</c> and <c>sc-debug</c> MCP
/// attached, streaming transcripts into the same log folder. Active session state is persisted
/// in <c>AutoFixState.&lt;instance&gt;.json</c>.
/// </summary>
public static class AutoFixService
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AutoFixService));
    private static readonly JsonSerializerOptions StateJsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// How long a session may hold the scheduler back before it is stopped. Configured in
    /// <see cref="AppSettings.AutoFixTimeoutMinutes"/> (default 120 minutes).
    /// </summary>
    public static TimeSpan SessionTimeout =>
        TimeSpan.FromMinutes(Math.Clamp(Settings.AutoFixTimeoutMinutes, 5, 720));

    private static readonly object Sync = new();
    private static State? _state;

    private static string? _activeInProcessSessionId;
    private static IAgentAcpSession? _activeInProcessSession;
    private static CancellationTokenSource? _activeInProcessCts;

    /// <summary>Where briefs and transcripts go, beside the app's own log.</summary>
    public static string SessionFolder => Path.Join(AppContext.BaseDirectory, "Logs", "AutoFix");

    private static string StatePath =>
        Path.Join(SettingsService.MachineConfigRoot, $"AutoFixState.{DebugInstanceContext.InstanceId}.json");

    public sealed class Session
    {
        public string SessionId { get; set; } = "";
        public string ExecutionMode { get; set; } = "cli";
        public int ProcessId { get; set; }
        public DateTime ProcessStartTime { get; set; }
        public DateTime LaunchedAt { get; set; }
        public string AgentId { get; set; } = "";
        public string AgentName { get; set; } = "";
        public string? Model { get; set; }
        public string? Effort { get; set; }
        public List<string> TriedAgents { get; set; } = [];
        public string Trigger { get; set; } = "";
        public List<string> Items { get; set; } = [];
        public string PromptPath { get; set; } = "";
        public string LogPath { get; set; } = "";

        [JsonIgnore]
        public bool IsInProcess =>
            ExecutionMode.Equals("acp", StringComparison.OrdinalIgnoreCase)
            || ExecutionMode.Equals("api", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public string DisplayLabel
        {
            get
            {
                var name = !string.IsNullOrWhiteSpace(AgentName)
                    ? AgentName
                    : !string.IsNullOrWhiteSpace(AgentId)
                        ? AgentCatalogService.DisplayName(AgentId)
                        : "Agent";
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(ExecutionMode))
                    parts.Add(ExecutionMode.ToUpperInvariant());
                if (!string.IsNullOrWhiteSpace(Model))
                    parts.Add($"model={Model}");
                if (!string.IsNullOrWhiteSpace(Effort))
                    parts.Add($"effort={Effort}");
                return parts.Count > 0 ? $"{name} ({string.Join(", ", parts)})" : name;
            }
        }
    }

    private sealed class State
    {
        public Session? Session { get; set; }

        /// <summary>When each item was last given to an agent, for the cooldown.</summary>
        public Dictionary<string, DateTime> HandedOff { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The session before the current one, kept so its transcript can be found.</summary>
        public Session? LastSession { get; set; }
    }

    /// <summary>
    /// Called when a scheduled round ends. Items that came through clear their
    /// cooldown; the failures not handed to an agent lately are handed to one now.
    /// </summary>
    public static Task<AutoFixOutcome> OnRoundFinishedAsync(
        ScheduledRunKind kind,
        IReadOnlyList<SoftwareItem> items,
        bool cancelled
    ) =>
        OnRoundFinishedAsync(
            kind == ScheduledRunKind.Full ? "scheduled full run" : "frequent check",
            items,
            cancelled
        );

    /// <summary>Manual batches also hand off transfer timeouts, once the browser is free.</summary>
    public static Task<AutoFixOutcome> OnTimeoutsFinishedAsync(
        IReadOnlyList<SoftwareItem> items,
        bool cancelled,
        string? promptOverride = null
    ) =>
        OnRoundFinishedAsync(
            "download timeout",
            items,
            cancelled,
            promptOverride,
            timeoutsOnly: true
        );

    private static async Task<AutoFixOutcome> OnRoundFinishedAsync(
        string trigger,
        IReadOnlyList<SoftwareItem> items,
        bool cancelled,
        string? promptOverride = null,
        bool timeoutsOnly = false
    )
    {
        var enabled = items.Where(item => item.Enabled).ToList();

        lock (Sync)
        {
            var state = LoadState();
            var cleared = enabled
                .Where(item => IsConclusive(item.Status))
                .Count(item => state.HandedOff.Remove(item.Name));
            if (cleared > 0)
                SaveState(state);
        }

        // Someone stopped it: whatever is half-done says nothing about the recipes.
        if (cancelled)
            return new AutoFixOutcome(false, "The round was cancelled.");

        if (string.IsNullOrWhiteSpace(Settings.AutoFixAgentId))
            return new AutoFixOutcome(false, "Auto-fix is off.");

        var failed = enabled
            .Where(item =>
                item.Status == DownloadingStatus.Failed
                && (!timeoutsOnly || item.DownloadTimedOut)
            )
            .ToList();
        if (failed.Count == 0)
            return new AutoFixOutcome(false, "Nothing failed.");

        List<string> names;
        lock (Sync)
            names = AutoFixPlanner.SelectForHandOff(
                failed.Select(item => item.Name),
                LoadState().HandedOff,
                DateTime.Now
            );

        if (names.Count == 0)
        {
            var message =
                $"{failed.Count} item(s) failed, all handed to an agent within the last "
                + $"{AutoFixPlanner.HandOffCooldown.TotalHours:0} hours";
            Log.ZLogInformation($"{message}; not starting another session");
            return new AutoFixOutcome(false, message);
        }

        return await LaunchAsync(
            trigger,
            failed.Where(item => names.Contains(item.Name)).Select(ToFailure).ToList(),
            providerIdOverride: null,
            promptOverride: promptOverride
        );
    }

    public static AutoFixFailure ToFailure(SoftwareItem item) =>
        new(item.Name, item.WebPage, item.Status.ToString(), item.ErrorMessage, item.LastChecked);

    /// <summary>The outcomes that say the recipe still works.</summary>
    private static bool IsConclusive(DownloadingStatus status) =>
        status
            is DownloadingStatus.Downloaded
                or DownloadingStatus.SameFileAlreadyDownloaded
                or DownloadingStatus.HasUpdate;

    /// <summary>
    /// Starts an agent on <paramref name="failures"/>, automatically falling back across
    /// <see cref="AppSettings.AutoFixFallbackAgents"/> when the preferred provider is unavailable
    /// or fails to launch.
    /// </summary>
    public static async Task<AutoFixOutcome> LaunchAsync(
        string trigger,
        IReadOnlyList<AutoFixFailure> failures,
        string? providerIdOverride = null,
        string? promptOverride = null,
        string? modelOverride = null,
        string? effortOverride = null,
        bool allowFallback = true
    )
    {
        var primaryId = string.IsNullOrWhiteSpace(providerIdOverride)
            ? Settings.AutoFixAgentId
            : AgentCatalogService.NormalizeProviderId(providerIdOverride);
        if (string.IsNullOrWhiteSpace(primaryId))
            return new AutoFixOutcome(false, "No agent selected.");

        if (IsBusy(out var busy))
            return Refuse($"Not starting an agent: {busy}");

        var repository = ResolveRepository(out var repositoryProblem);
        if (repository is null)
            return Refuse($"Not starting an agent: {repositoryProblem}");

        AgentCatalogService.RefreshIfChanged();

        var candidates = allowFallback
            ? AutoFixPlanner.BuildCandidateChain(primaryId, Settings.AutoFixFallbackAgents)
            : [primaryId];
        if (candidates.Count == 0)
            return new AutoFixOutcome(false, "No agent selected.");

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var promptPath = Path.Join(SessionFolder, $"{stamp}-prompt.md");
        var logPath = Path.Join(SessionFolder, $"{stamp}-agent.log");

        string prompt;
        try
        {
            Directory.CreateDirectory(SessionFolder);
            PruneOldSessions();
            prompt =
                promptOverride
                ?? AutoFixPlanner.BuildPrompt(BuildContext(trigger, failures, repository));
            File.WriteAllText(promptPath, prompt, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to prepare auto-fix prompt");
            return new AutoFixOutcome(false, $"Failed to prepare auto-fix prompt: {ex.Message}");
        }

        var tried = new List<string>();
        var skippedReasons = new List<string>();

        foreach (var candidateId in candidates)
        {
            tried.Add(candidateId);
            var plan = AgentCatalogService.ResolveAutoFixPlan(candidateId);
            if (plan.Kind == AgentExecutionKind.Unavailable)
            {
                var reason = plan.UnavailableReason ?? $"{plan.DisplayName} is unavailable";
                skippedReasons.Add($"{candidateId}: {reason}");
                Log.ZLogWarning($"Auto-fix provider '{candidateId}' unavailable: {reason}");
                continue;
            }

            var isPrimary = candidateId.Equals(primaryId, StringComparison.OrdinalIgnoreCase);
            var (model, effort) = ResolveModelAndEffort(
                plan.ProviderId,
                isPrimary ? modelOverride : null,
                isPrimary ? effortOverride : null
            );

            if (plan.Kind is AgentExecutionKind.BuiltInCli or AgentExecutionKind.CustomCli)
            {
                var cliOutcome = TryStartCliSession(
                    plan,
                    trigger,
                    failures,
                    repository,
                    promptPath,
                    logPath,
                    model,
                    effort,
                    tried,
                    out var cliError
                );
                if (cliOutcome is not null)
                    return cliOutcome;

                skippedReasons.Add($"{candidateId}: {cliError}");
                continue;
            }

            if (plan.Kind is AgentExecutionKind.Acp or AgentExecutionKind.Api)
            {
                var sessionOutcome = await TryStartInProcessSessionAsync(
                    plan,
                    trigger,
                    failures,
                    repository,
                    promptPath,
                    logPath,
                    prompt,
                    model,
                    effort,
                    tried
                );
                if (sessionOutcome.Outcome is not null)
                    return sessionOutcome.Outcome;

                skippedReasons.Add($"{candidateId}: {sessionOutcome.Error}");
            }
        }

        var failureMessage =
            skippedReasons.Count > 0
                ? $"No available auto-fix agent could be started ({string.Join("; ", skippedReasons)})."
                : "No available auto-fix agent could be started.";
        return Refuse(failureMessage);
    }

    private static (string? Model, string? Effort) ResolveModelAndEffort(
        string providerId,
        string? modelOverride,
        string? effortOverride
    )
    {
        var configured = Settings.GetAutoFixModelChoice(providerId);
        var model = !string.IsNullOrWhiteSpace(modelOverride)
            ? modelOverride.Trim()
            : configured?.Model;
        var effort = !string.IsNullOrWhiteSpace(effortOverride)
            ? effortOverride.Trim()
            : configured?.Effort;
        return (model, effort);
    }

    private static AutoFixOutcome? TryStartCliSession(
        AutoFixAgentPlan plan,
        string trigger,
        IReadOnlyList<AutoFixFailure> failures,
        string repository,
        string promptPath,
        string logPath,
        string? model,
        string? effort,
        IReadOnlyList<string> tried,
        out string error
    )
    {
        error = "";
        try
        {
            var command = AutoFixPlanner.BuildCliCommand(plan, promptPath, repository, model, effort);
            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                // To a file, not a pipe: the agent kills this process when it rebuilds
                // the client, and its output must not die with it.
                Arguments = $"/d /s /c \"{command} > \"{logPath}\" 2>&1\"",
                WorkingDirectory = repository,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // A client started from inside an agent session inherits its markers:
            // Claude Code refuses to start when it thinks it is nested in itself, and
            // an Antigravity host passes session/profile variables that would hijack a
            // child agy process.
            StripInheritedAgentVariables(startInfo.Environment);
            foreach (var (key, value) in plan.Environment)
                startInfo.Environment[key] = value;

            var process =
                Process.Start(startInfo)
                ?? throw new InvalidOperationException("cmd.exe did not start");

            var session = new Session
            {
                SessionId = Guid.NewGuid().ToString("N"),
                ExecutionMode = "cli",
                ProcessId = process.Id,
                ProcessStartTime = process.StartTime,
                LaunchedAt = DateTime.Now,
                AgentId = plan.ProviderId,
                AgentName = plan.DisplayName,
                Model = model,
                Effort = effort,
                TriedAgents = [.. tried],
                Trigger = trigger,
                Items = failures.Select(failure => failure.Name).ToList(),
                PromptPath = promptPath,
                LogPath = logPath,
            };

            lock (Sync)
            {
                var state = LoadState();
                state.Session = session;
                foreach (var name in session.Items)
                    state.HandedOff[name] = session.LaunchedAt;
                SaveState(state);
            }

            WatchExit(process, session);

            var fallbackNote = tried.Count > 1 ? $" (fallback after {string.Join(" -> ", tried.Take(tried.Count - 1))})" : "";
            var message =
                $"Started {session.DisplayLabel} (pid {process.Id}){fallbackNote} on "
                + $"{failures.Count} failed item(s) from the {trigger}: {string.Join(", ", session.Items)}. "
                + $"Transcript: {logPath}";
            Log.ZLogInformation($"{message}");
            return new AutoFixOutcome(true, message);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.ZLogWarning(ex, $"Failed to start CLI auto-fix provider '{plan.ProviderId}'");
            return null;
        }
    }

    private static async Task<(AutoFixOutcome? Outcome, string Error)> TryStartInProcessSessionAsync(
        AutoFixAgentPlan plan,
        string trigger,
        IReadOnlyList<AutoFixFailure> failures,
        string repository,
        string promptPath,
        string logPath,
        string prompt,
        string? model,
        string? effort,
        IReadOnlyList<string> tried
    )
    {
        var launchMode = plan.Kind == AgentExecutionKind.Acp
            ? AgentLaunchMode.Acp
            : AgentLaunchMode.Api;
        var modeLabel = plan.Kind == AgentExecutionKind.Acp ? "acp" : "api";

        AgentLaunchResult launch;
        try
        {
            using var openCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var request = new AgentLaunchRequest(
                plan.ProviderId,
                launchMode,
                repository,
                McpServer: AgentCatalogService.BuildDebugMcpServer(repository)
            );
            launch = await AgentCatalogService.GetRuntime().OpenAsync(request, openCts.Token);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open JeekTools {modeLabel} session for '{plan.ProviderId}'");
            return (null, ex.Message);
        }

        if (launch.Status != AgentLaunchStatus.AcpCreated || launch.AcpSession is not { } acpSession)
        {
            var reason = launch.Message ?? $"Failed to open {plan.DisplayName} ({launch.Status})";
            Log.ZLogWarning($"Could not start {modeLabel} auto-fix provider '{plan.ProviderId}': {reason}");
            return (null, reason);
        }

        var sessionId = Guid.NewGuid().ToString("N");
        var session = new Session
        {
            SessionId = sessionId,
            ExecutionMode = modeLabel,
            ProcessId = Environment.ProcessId,
            ProcessStartTime = Process.GetCurrentProcess().StartTime,
            LaunchedAt = DateTime.Now,
            AgentId = plan.ProviderId,
            AgentName = plan.DisplayName,
            Model = model,
            Effort = effort,
            TriedAgents = [.. tried],
            Trigger = trigger,
            Items = failures.Select(failure => failure.Name).ToList(),
            PromptPath = promptPath,
            LogPath = logPath,
        };

        var timeoutCts = new CancellationTokenSource(SessionTimeout);
        lock (Sync)
        {
            _activeInProcessSessionId = sessionId;
            _activeInProcessSession = acpSession;
            _activeInProcessCts = timeoutCts;

            var state = LoadState();
            state.Session = session;
            foreach (var name in session.Items)
                state.HandedOff[name] = session.LaunchedAt;
            SaveState(state);
        }

        _ = Task.Run(() => RunInProcessSessionAsync(session, acpSession, prompt, model, effort, timeoutCts));

        var fallbackNote = tried.Count > 1 ? $" (fallback after {string.Join(" -> ", tried.Take(tried.Count - 1))})" : "";
        var message =
            $"Started {session.DisplayLabel}{fallbackNote} on "
            + $"{failures.Count} failed item(s) from the {trigger}: {string.Join(", ", session.Items)}. "
            + $"Transcript: {logPath}";
        Log.ZLogInformation($"{message}");
        return (new AutoFixOutcome(true, message), "");
    }

    private static async Task RunInProcessSessionAsync(
        Session session,
        IAgentAcpSession acpSession,
        string prompt,
        string? model,
        string? effort,
        CancellationTokenSource cts
    )
    {
        var logGate = new object();
        var loggedOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
        var loggedTools = new Dictionary<string, string>(StringComparer.Ordinal);

        void AppendTranscript(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            lock (logGate)
            {
                try
                {
                    File.AppendAllText(session.LogPath, text, new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    Log.ZLogDebug(ex, $"Could not append auto-fix transcript {session.LogPath}");
                }
            }
        }

        void OnSnapshot(AcpSessionSnapshot snapshot)
        {
            var chunk = new StringBuilder();
            lock (logGate)
            {
                foreach (var item in snapshot.Items)
                {
                    if (item.Kind == AcpTimelineItemKind.UserMessage)
                        continue;

                    if (item.Kind == AcpTimelineItemKind.ToolCall)
                    {
                        var summary = $"{item.Title}:{item.ToolStatus}:{item.IsError}";
                        if (!loggedTools.TryGetValue(item.Id, out var prev) || prev != summary)
                        {
                            loggedTools[item.Id] = summary;
                            chunk.AppendLine($"[Tool {item.ToolStatus ?? "call"}] {item.Title ?? item.Id}");
                        }
                        continue;
                    }

                    var text = item.Text ?? "";
                    loggedOffsets.TryGetValue(item.Id, out var offset);
                    if (text.Length > offset)
                    {
                        if (offset == 0 && item.Kind == AcpTimelineItemKind.Thought)
                            chunk.Append("[Thought] ");
                        else if (offset == 0 && item.Kind == AcpTimelineItemKind.SystemNotice)
                            chunk.Append("[System] ");
                        chunk.Append(text[offset..]);
                        loggedOffsets[item.Id] = text.Length;
                    }
                }
            }

            if (chunk.Length > 0)
                AppendTranscript(chunk.ToString());
        }

        AppendTranscript(
            $"[SoftwareCrawler] {DateTime.Now:yyyy-MM-dd HH:mm:ss} Starting {session.DisplayLabel}\n"
        );

        try
        {
            acpSession.AutoApproveAll = true;
            acpSession.StateChanged += OnSnapshot;

            await AgentModelCatalog.ApplySessionModelAsync(acpSession, model, effort, cts.Token);
            var turn = await acpSession.SendPromptAsync(
                [AcpPromptContent.FromText(prompt)],
                cts.Token
            );

            AppendTranscript(
                $"\n[SoftwareCrawler] {DateTime.Now:yyyy-MM-dd HH:mm:ss} Finished (stopReason={turn.StopReason}"
                    + (string.IsNullOrWhiteSpace(turn.ErrorMessage) ? "" : $", error={turn.ErrorMessage}")
                    + ")\n"
            );
            Log.ZLogInformation(
                $"{session.DisplayLabel} finished (stopReason={turn.StopReason}); transcript: {session.LogPath}"
            );
        }
        catch (OperationCanceledException)
        {
            try
            {
                await acpSession.CancelTurnAsync();
            }
            catch
            {
                // Best effort cancellation.
            }

            AppendTranscript(
                $"\n[SoftwareCrawler] {DateTime.Now:yyyy-MM-dd HH:mm:ss} Session cancelled or timed out.\n"
            );
            Log.ZLogInformation($"{session.DisplayLabel} was cancelled or timed out; transcript: {session.LogPath}");
        }
        catch (Exception ex)
        {
            AppendTranscript(
                $"\n[SoftwareCrawler] {DateTime.Now:yyyy-MM-dd HH:mm:ss} Error: {ex.Message}\n"
            );
            Log.ZLogWarning(ex, $"{session.DisplayLabel} failed");
        }
        finally
        {
            acpSession.StateChanged -= OnSnapshot;
            try
            {
                await acpSession.DisposeAsync();
            }
            catch
            {
                // Ignore dispose errors.
            }

            lock (Sync)
            {
                if (_activeInProcessSessionId == session.SessionId)
                {
                    _activeInProcessSessionId = null;
                    _activeInProcessSession = null;
                    _activeInProcessCts = null;
                }
            }

            cts.Dispose();
            EndSession(session.SessionId, session.ProcessId);
        }
    }

    private static readonly string[] InheritedAgentVariables =
    [
        "CLAUDECODE",
        "CLAUDE_CODE_ENTRYPOINT",
        "CODEX_SANDBOX",
        "CODEX_SANDBOX_NETWORK_DISABLED",
    ];

    private static readonly string[] InheritedAgentVariablePrefixes =
    [
        "ANTIGRAVITY_",
        "AGY_",
    ];

    private static void StripInheritedAgentVariables(IDictionary<string, string?> environment)
    {
        var hasAntigravityHostProfile = environment.Keys.Any(key =>
            string.Equals(key, "ANTIGRAVITY_APP_DATA_DIR", StringComparison.OrdinalIgnoreCase)
        );

        foreach (var name in InheritedAgentVariables)
            environment.Remove(name);

        foreach (
            var key in environment
                .Keys.Where(key =>
                    InheritedAgentVariablePrefixes.Any(prefix =>
                        key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    )
                    || (
                        hasAntigravityHostProfile
                        && string.Equals(key, "GEMINI_HOME", StringComparison.OrdinalIgnoreCase)
                    )
                )
                .ToList()
        )
        {
            environment.Remove(key);
        }
    }

    /// <summary>How long briefs and transcripts are kept: long enough to look back on a month of fixes.</summary>
    private static readonly TimeSpan SessionFileRetention = TimeSpan.FromDays(30);

    private static void PruneOldSessions()
    {
        foreach (var file in new DirectoryInfo(SessionFolder).EnumerateFiles())
        {
            try
            {
                if (DateTime.Now - file.LastWriteTime > SessionFileRetention)
                    file.Delete();
            }
            catch (Exception ex)
            {
                Log.ZLogDebug(ex, $"Could not delete the old session file {file.FullName}");
            }
        }
    }

    private static AutoFixOutcome Refuse(string message)
    {
        Log.ZLogWarning($"{message}");
        return new AutoFixOutcome(false, message);
    }

    /// <summary>Reports the end of a CLI session this instance started itself.</summary>
    private static void WatchExit(Process process, Session session)
    {
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            int? exitCode = null;
            try
            {
                exitCode = process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                // Already disposed; the code is in the transcript anyway.
            }

            Log.ZLogInformation(
                $"{session.DisplayLabel} (pid {session.ProcessId}) finished with exit code {exitCode}; transcript: {session.LogPath}"
            );
            EndSession(session.SessionId, session.ProcessId);
            process.Dispose();
        };
    }

    private static void EndSession(string? sessionId, int processId)
    {
        lock (Sync)
        {
            var state = LoadState();
            if (state.Session is null)
                return;

            var matches = !string.IsNullOrWhiteSpace(sessionId)
                && !string.IsNullOrWhiteSpace(state.Session.SessionId)
                    ? string.Equals(state.Session.SessionId, sessionId, StringComparison.Ordinal)
                    : state.Session.ProcessId == processId;
            if (!matches)
                return;

            state.LastSession = state.Session;
            state.Session = null;
            SaveState(state);
        }
    }

    /// <summary>
    /// True while an agent session is at work, with the reason the scheduler shows.
    /// Notices a session that ended while another instance was watching it, and
    /// ends one that has run past <see cref="SessionTimeout"/>.
    /// </summary>
    public static bool IsBusy(out string reason)
    {
        reason = "";
        Session? session;
        lock (Sync)
            session = LoadState().Session;

        if (session is null)
            return false;

        if (!IsAlive(session))
        {
            Log.ZLogInformation(
                $"{session.DisplayLabel} (pid {session.ProcessId}) is no longer running; transcript: {session.LogPath}"
            );
            EndSession(session.SessionId, session.ProcessId);
            return false;
        }

        var timeout = SessionTimeout;
        if (DateTime.Now - session.LaunchedAt > timeout)
        {
            Log.ZLogWarning(
                $"{session.DisplayLabel} (pid {session.ProcessId}) has run past {timeout.TotalMinutes:0} minutes; stopping it"
            );
            StopSession(session);
            EndSession(session.SessionId, session.ProcessId);
            return false;
        }

        reason =
            $"{session.DisplayLabel} has been fixing "
            + $"{string.Join(", ", session.Items)} since {session.LaunchedAt:HH:mm}";
        return true;
    }

    /// <summary>Stops the running session, if any. For the debug tools.</summary>
    public static bool Cancel()
    {
        Session? session;
        lock (Sync)
            session = LoadState().Session;

        if (session is null || !IsAlive(session))
            return false;

        StopSession(session);
        EndSession(session.SessionId, session.ProcessId);
        Log.ZLogInformation($"Stopped {session.DisplayLabel} (pid {session.ProcessId})");
        return true;
    }

    /// <summary>
    /// Cancels any in-process ACP/API session when the app exits. Detached CLI sessions
    /// are intentionally left running so they can rebuild and restart the app.
    /// </summary>
    public static void Shutdown()
    {
        CancellationTokenSource? cts;
        IAgentAcpSession? session;
        lock (Sync)
        {
            cts = _activeInProcessCts;
            session = _activeInProcessSession;
            _activeInProcessSessionId = null;
            _activeInProcessSession = null;
            _activeInProcessCts = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore shutdown cancel errors.
        }

        if (session is not null)
        {
            try
            {
                session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore shutdown dispose errors.
            }
        }
    }

    /// <summary>Clears every item's cooldown. For the debug tools.</summary>
    public static int ForgetHandOffs()
    {
        lock (Sync)
        {
            var state = LoadState();
            var count = state.HandedOff.Count;
            state.HandedOff.Clear();
            SaveState(state);
            return count;
        }
    }

    /// <summary>
    /// The checkout the agent works in: the configured one, or the one this copy was
    /// built from. Null when neither is a git checkout.
    /// </summary>
    public static string? ResolveRepository(out string problem)
    {
        problem = "";
        var configured = Settings.AutoFixRepository;
        var root = configured.Length > 0 ? configured : DebugInstanceContext.WorkspaceRoot;

        try
        {
            root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            var dotGit = Path.Join(root, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
                return root;
        }
        catch (Exception ex)
        {
            problem = $"'{root}' is not a usable path ({ex.Message})";
            return null;
        }

        problem =
            configured.Length > 0
                ? $"the configured repository '{root}' is not a git checkout"
                : $"this copy does not run from a git checkout ({root}); set the repository in Settings";
        return null;
    }

    /// <summary>
    /// How the agent restarts the client when it is done. The script rebuilds only
    /// when the client runs from the repository's own bin folder; an installed copy
    /// picks up pushed changes through its updater instead.
    /// </summary>
    public static string BuildRestartCommand(string repository)
    {
        var clientFolder = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var script = Path.Join(clientFolder, "RestartClient.ps1");
        var builtHere = string.Equals(
            clientFolder,
            Path.GetFullPath(Path.Join(repository, "bin")).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase
        );

        var command = $"powershell -NoProfile -ExecutionPolicy Bypass -File \"{script}\"";
        if (builtHere)
            command += $" -Configuration {(DebugInstanceContext.IsDebugBuild ? "Debug" : "Release")}";
        return command;
    }

    public static AutoFixContext BuildContext(
        string trigger,
        IReadOnlyList<AutoFixFailure> failures,
        string repository
    ) =>
        new(
            trigger,
            DateTime.Now,
            failures,
            repository,
            Environment.ProcessPath ?? Path.Join(AppContext.BaseDirectory, "SoftwareCrawler.exe"),
            Environment.ProcessId,
            DebugInstanceContext.IsDebugBuild,
            SoftwareManager.ActiveSoftwarePath,
            Path.Join(AppContext.BaseDirectory, "Logs", "SoftwareCrawler.log"),
            BuildRestartCommand(repository)
        );

    /// <summary>What the debug tools report.</summary>
    public static string DescribeStatus()
    {
        AgentCatalogService.RefreshIfChanged();

        var sb = new StringBuilder();
        var primaryId = Settings.AutoFixAgentId;
        if (string.IsNullOrWhiteSpace(primaryId))
        {
            sb.AppendLine("Agent: Off");
        }
        else
        {
            var plan = AgentCatalogService.ResolveAutoFixPlan(primaryId);
            var choice = Settings.GetAutoFixModelChoice(primaryId);
            sb.Append($"Agent: {plan.DisplayName} ({plan.ProviderId}) [{plan.Kind}]");
            if (!string.IsNullOrWhiteSpace(choice?.Model))
                sb.Append($", model={choice.Model}");
            if (!string.IsNullOrWhiteSpace(choice?.Effort))
                sb.Append($", effort={choice.Effort}");
            if (plan.Kind == AgentExecutionKind.Unavailable && !string.IsNullOrWhiteSpace(plan.UnavailableReason))
                sb.Append($" — unavailable: {plan.UnavailableReason}");
            sb.AppendLine();
        }

        sb.AppendLine(
            "Fallback agents: "
                + (
                    Settings.AutoFixFallbackAgents.Count == 0
                        ? "(none)"
                        : string.Join(
                            " -> ",
                            Settings.AutoFixFallbackAgents.Select(id =>
                                $"{AgentCatalogService.DisplayName(id)} ({id})"
                            )
                        )
                )
        );
        sb.AppendLine($"Shared agents dir: {AgentCatalogService.SharedDirectory}");
        sb.AppendLine($"Catalog: {AgentCatalogService.SummaryText()}");

        var repository = ResolveRepository(out var problem);
        sb.AppendLine($"Repository: {repository ?? $"(unusable: {problem})"}");
        if (repository is not null)
            sb.AppendLine($"Restart command: {BuildRestartCommand(repository)}");
        sb.AppendLine($"Session folder: {SessionFolder}");
        sb.AppendLine($"State file: {StatePath}");
        sb.AppendLine(
            $"Cooldown: {AutoFixPlanner.HandOffCooldown.TotalHours:0} h, session timeout: {SessionTimeout.TotalMinutes:0} min"
        );

        sb.AppendLine($"Busy: {(IsBusy(out var reason) ? reason : "no")}");

        State state;
        lock (Sync)
            state = LoadState();

        AppendSession(sb, "Current session", state.Session);
        AppendSession(sb, "Last session", state.LastSession);

        sb.AppendLine("Handed off:");
        if (state.HandedOff.Count == 0)
            sb.AppendLine("  (none)");
        else
            foreach (var (name, at) in state.HandedOff.OrderBy(pair => pair.Value))
                sb.AppendLine($"  {name}\t{at:yyyy-MM-dd HH:mm}");

        return sb.ToString();

        static void AppendSession(StringBuilder sb, string title, Session? session)
        {
            if (session is null)
            {
                sb.AppendLine($"{title}: (none)");
                return;
            }

            sb.AppendLine(
                $"{title}: {session.DisplayLabel}, pid {session.ProcessId}, "
                    + $"launched {session.LaunchedAt:yyyy-MM-dd HH:mm:ss} by the {session.Trigger}"
            );
            if (session.TriedAgents.Count > 1)
                sb.AppendLine($"  Tried: {string.Join(" -> ", session.TriedAgents)}");
            sb.AppendLine($"  Items: {string.Join(", ", session.Items)}");
            sb.AppendLine($"  Prompt: {session.PromptPath}");
            sb.AppendLine($"  Transcript: {session.LogPath}");
        }
    }

    /// <summary>The last lines of a transcript, for the debug tools.</summary>
    public static string TailTranscript(int lines)
    {
        Session? session;
        lock (Sync)
        {
            var state = LoadState();
            session = state.Session ?? state.LastSession;
        }

        if (session is null || !File.Exists(session.LogPath))
            return "(no transcript)";

        try
        {
            using var stream = new FileStream(
                session.LogPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using var reader = new StreamReader(stream);
            var all = reader.ReadToEnd().Split('\n');
            return string.Join('\n', all.TakeLast(lines));
        }
        catch (Exception ex)
        {
            return $"(cannot read {session.LogPath}: {ex.Message})";
        }
    }

    private static bool IsAlive(Session session)
    {
        if (session.IsInProcess)
        {
            lock (Sync)
                return !string.IsNullOrEmpty(session.SessionId)
                    && string.Equals(_activeInProcessSessionId, session.SessionId, StringComparison.Ordinal);
        }

        try
        {
            using var process = Process.GetProcessById(session.ProcessId);
            // A recycled pid belongs to some other program; the start time tells them apart.
            return !process.HasExited
                && Math.Abs((process.StartTime - session.ProcessStartTime).TotalSeconds) < 2;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void StopSession(Session session)
    {
        if (session.IsInProcess)
        {
            CancellationTokenSource? cts;
            lock (Sync)
                cts = string.Equals(_activeInProcessSessionId, session.SessionId, StringComparison.Ordinal)
                    ? _activeInProcessCts
                    : null;

            try
            {
                cts?.Cancel();
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to cancel in-process agent session ({session.SessionId})");
            }
            return;
        }

        KillCliSession(session);
    }

    /// <summary>
    /// Kills the CLI session's process tree, except any client in it. The agent starts
    /// the client it tests — and the one asking may be that very client — so
    /// Process.Kill(entireProcessTree) would take the app down with the agent.
    /// </summary>
    private static void KillCliSession(Session session)
    {
        try
        {
            foreach (var pid in ProcessTree.DescendantsFirst(session.ProcessId, spare: "SoftwareCrawler.exe"))
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    process.Kill();
                }
                catch (Exception)
                {
                    // Already gone.
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to stop the agent session (pid {session.ProcessId})");
        }
    }

    private static State LoadState()
    {
        if (_state is not null)
            return _state;

        try
        {
            if (File.Exists(StatePath))
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath));
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read {StatePath}; starting from a clean state");
        }

        _state ??= new State();
        _state.HandedOff = new Dictionary<string, DateTime>(_state.HandedOff, StringComparer.Ordinal);
        return _state;
    }

    private static void SaveState(State state)
    {
        _state = state;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var tempPath = StatePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(state, StateJsonOptions));
            File.Move(tempPath, StatePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to save {StatePath}");
        }
    }

    /// <summary>Parent links from a Toolhelp snapshot; .NET exposes no parent pid.</summary>
    private static class ProcessTree
    {
        private const uint Th32csSnapProcess = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// The root and everything under it, deepest first so nothing is left to
        /// respawn what was just killed. A process named <paramref name="spare"/> is
        /// left out together with everything under it.
        /// </summary>
        public static List<int> DescendantsFirst(int root, string spare)
        {
            var entries = Snapshot();
            var order = new List<int> { root };
            for (var i = 0; i < order.Count; i++)
            {
                var parent = order[i];
                order.AddRange(
                    entries
                        .Where(entry =>
                            entry.Parent == parent
                            && entry.Id != parent
                            && entry.Id != Environment.ProcessId
                            && !string.Equals(entry.Name, spare, StringComparison.OrdinalIgnoreCase)
                            && !order.Contains(entry.Id)
                        )
                        .Select(entry => entry.Id)
                );
            }

            order.Reverse();
            return order;
        }

        private static List<(int Id, int Parent, string Name)> Snapshot()
        {
            var result = new List<(int, int, string)>();
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                return result;

            try
            {
                var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
                if (!Process32FirstW(snapshot, ref entry))
                    return result;

                do
                    result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile));
                while (Process32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }

            return result;
        }
    }
}
