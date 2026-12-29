using JeekTools;
using JeekTools.Agents;
using JeekTools.Agents.Windows;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace SoftwareCrawler.Services;

public enum AgentExecutionKind
{
    Unavailable,
    BuiltInCli,
    CustomCli,
    Acp,
    Api,
}

public sealed record AgentProviderOption(
    string Id,
    string DisplayName,
    string ModeBadge,
    string SourceLabel,
    bool IsAvailable,
    string? UnavailableReason,
    AgentExecutionKind ExecutionKind,
    string? CliFamily,
    string? ExecutablePath
)
{
    public string Label
    {
        get
        {
            var meta = string.IsNullOrEmpty(SourceLabel)
                ? ModeBadge
                : $"{ModeBadge} · {SourceLabel}";
            var suffix = IsAvailable ? "" : " (unavailable)";
            return $"{DisplayName} [{meta}]{suffix}";
        }
    }
}

public sealed record AutoFixAgentPlan(
    string ProviderId,
    string DisplayName,
    AgentExecutionKind Kind,
    string? ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<string> ExtraArguments,
    IReadOnlyDictionary<string, string> Environment,
    string? CliFamily = null,
    string? UnavailableReason = null
);

/// <summary>
/// Unified AI Agent provider catalog and runtime backed by <c>JeekTools.Agents</c> and
/// <c>JeekTools.Agents.Windows</c>.
///
/// Reads shared provider overrides/custom definitions from <see cref="SharedAgentConfigStore.DefaultDirectory"/>
/// (<c>%APPDATA%\JeekTools\Agents</c>), merges built-in providers and T3 Code auto-discovered CLI/ACP
/// providers, and exposes models and reasoning efforts via <see cref="AgentModelCatalog"/> and
/// <see cref="AgentAcpModelCache.Shared"/>.
/// </summary>
public static class AgentCatalogService
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AgentCatalogService));
    private static readonly Lock Gate = new();

    private sealed record Snapshot(
        string DirectoryPath,
        string Stamp,
        bool DiscoverT3Acp,
        AgentRegistryConfig Baseline,
        IReadOnlySet<string> T3ProviderIds,
        IReadOnlySet<string> BuiltInIds,
        AgentRegistryConfig Effective,
        AgentRuntime Runtime,
        IReadOnlyList<AgentProviderInfo> Discovered,
        IReadOnlyList<AgentProviderOption> Providers
    );

    private static Snapshot? _snapshot;

    static AgentCatalogService()
    {
        AgentAcpModelCache.Shared.Updated += () => ModelsUpdated?.Invoke();
    }

    /// <summary>Raised when the shared agent config or T3 Code settings changed or were reloaded.</summary>
    public static event Action? Changed;

    /// <summary>Raised when background ACP model discovery finishes updating the shared cache.</summary>
    public static event Action? ModelsUpdated;

    public static string SharedDirectory => SharedAgentConfigStore.DefaultDirectory;

    public static DirectoryAgentConfigStore OpenSharedStore() => SharedAgentConfigStore.Open();

    /// <summary>
    /// Normalizes a provider ID, including legacy <c>AutoFixAgent</c> enum values
    /// (<c>None</c>, <c>ClaudeCode</c>, <c>Codex</c>, <c>GrokBuild</c>, <c>Antigravity</c>).
    /// </summary>
    public static string NormalizeProviderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "";

        var trimmed = id.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "none" or "off" or "0" => "",
            "claudecode" or "claude" or "1" => "claude",
            "codex" or "2" => "codex",
            "grokbuild" or "grok" or "3" => "grok",
            "antigravity" or "agy" or "4" => "antigravity",
            "t3" => "t3-code",
            _ => trimmed,
        };
    }

    /// <summary>Forces a fresh reload from the shared config store and T3 Code settings.</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            _snapshot = BuildSnapshot();
            AgentAcpModelCache.Shared.InvalidateCooldown();
        }

        Changed?.Invoke();
    }

    /// <summary>Reloads when the shared config folder or T3 Code settings file changed on disk.</summary>
    public static bool RefreshIfChanged()
    {
        var changed = false;
        lock (Gate)
        {
            var dir = SharedDirectory;
            var stamp = ComputeStamp(OpenSharedStore());
            if (
                _snapshot is null
                || !string.Equals(_snapshot.DirectoryPath, dir, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_snapshot.Stamp, stamp, StringComparison.Ordinal)
            )
            {
                var hadPrevious = _snapshot is not null;
                _snapshot = BuildSnapshot();
                changed = hadPrevious;
            }
        }

        if (changed)
            Changed?.Invoke();
        return changed;
    }

    private static Snapshot Current()
    {
        var changed = false;
        Snapshot snap;
        lock (Gate)
        {
            var dir = SharedDirectory;
            var stamp = ComputeStamp(OpenSharedStore());
            if (
                _snapshot is null
                || !string.Equals(_snapshot.DirectoryPath, dir, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_snapshot.Stamp, stamp, StringComparison.Ordinal)
            )
            {
                var hadPrevious = _snapshot is not null;
                _snapshot = BuildSnapshot();
                changed = hadPrevious;
            }

            snap = _snapshot;
        }

        if (changed)
            Changed?.Invoke();
        return snap;
    }

    private static string ComputeStamp(DirectoryAgentConfigStore store)
    {
        var sharedStamp = store.GetStamp();
        var t3 = T3CodeAcpDiscovery.GetSettingsStamp();
        return $"{sharedStamp}|t3:{t3.Path}:{t3.ModifiedUtc.Ticks}:{t3.Size}";
    }

    public static AgentRuntime GetRuntime() => Current().Runtime;

    public static (AgentRegistryConfig Baseline, IReadOnlySet<string> T3ProviderIds) GetBaselineForEditor()
    {
        var snap = Current();
        return (snap.Baseline, snap.T3ProviderIds);
    }

    public static IReadOnlyList<AgentProviderOption> GetAvailableProviders() => Current().Providers;

    public static AgentProviderConfig? FindProvider(string? providerId)
    {
        var id = NormalizeProviderId(providerId);
        if (id.Length == 0)
            return null;

        return Current()
            .Effective.Providers.FirstOrDefault(p =>
                p.Enabled != false && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            );
    }

    public static string DisplayName(string? providerId)
    {
        var id = NormalizeProviderId(providerId);
        if (id.Length == 0)
            return "Off";

        var snap = Current();
        var provider = snap.Effective.Providers.FirstOrDefault(p =>
            p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
        );
        if (provider is not null && !string.IsNullOrWhiteSpace(provider.DisplayName))
            return provider.DisplayName;

        return id;
    }

    public static string? ResolveDetectedPath(string providerId, string surfaceId)
    {
        var id = NormalizeProviderId(providerId);
        var snap = Current();
        var info = snap.Discovered.FirstOrDefault(i =>
            i.Provider.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            && i.Surface.Id.Equals(surfaceId, StringComparison.OrdinalIgnoreCase)
        );
        if (!string.IsNullOrWhiteSpace(info?.ExecutablePath))
            return info.ExecutablePath;

        var provider = snap.Effective.Providers.FirstOrDefault(p =>
            p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
        );
        var surface = provider?.Surfaces?.FirstOrDefault(s =>
            s.Id.Equals(surfaceId, StringComparison.OrdinalIgnoreCase)
        );
        return surface?.Probe is { } probe ? AgentCliLocator.Default.Locate(probe) : null;
    }

    public static string? ResolveCliFamily(string? providerId)
    {
        var id = NormalizeProviderId(providerId);
        if (id.Length == 0)
            return null;

        var snap = Current();
        var provider = snap.Effective.Providers.FirstOrDefault(p =>
            p.Enabled != false && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
        );
        if (provider is null)
            return id.ToLowerInvariant() is "claude" or "codex" or "grok" or "antigravity"
                ? id.ToLowerInvariant()
                : null;

        var terminal = AgentModelCatalog.FindEnabledSurface(provider, AgentSurface.Terminal);
        var probedPath = terminal is null
            ? null
            : FindDiscovered(snap, provider.Id, terminal.Id)?.ExecutablePath;
        return InferCliFamily(provider, terminal, probedPath);
    }

    public static IReadOnlyList<AgentModelInfo> GetModels(string? providerId)
    {
        var id = NormalizeProviderId(providerId);
        if (id.Length == 0)
            return [];

        var snap = Current();
        var provider = snap.Effective.Providers.FirstOrDefault(p =>
            p.Enabled != false && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
        );
        if (provider is null)
            return [];

        var terminal = AgentModelCatalog.FindEnabledSurface(provider, AgentSurface.Terminal);
        var probedPath = terminal is null
            ? null
            : FindDiscovered(snap, provider.Id, terminal.Id)?.ExecutablePath;
        return AgentModelCatalog.GetModels(provider, probedPath, AgentAcpModelCache.Shared);
    }

    public static IReadOnlyList<string> GetEfforts(
        string? providerId,
        IReadOnlyList<AgentModelInfo> models,
        string? selectedModel
    ) => AgentModelCatalog.GetEfforts(ResolveCliFamily(providerId), models, selectedModel);

    public static Task RefreshAcpModelsAsync(
        string? workspaceDirectory = null,
        bool force = false,
        CancellationToken ct = default
    )
    {
        var snap = Current();
        var workspace =
            !string.IsNullOrWhiteSpace(workspaceDirectory) && Directory.Exists(workspaceDirectory)
                ? workspaceDirectory
                : Directory.Exists(DebugInstanceContext.WorkspaceRoot)
                    ? DebugInstanceContext.WorkspaceRoot
                    : Environment.CurrentDirectory;

        return AgentAcpModelCache.Shared.RefreshAsync(
            snap.Runtime,
            snap.Effective,
            snap.Discovered,
            workspace,
            force,
            cancellationToken: ct
        );
    }

    public static AutoFixAgentPlan ResolveAutoFixPlan(string? providerId)
    {
        var id = NormalizeProviderId(providerId);
        if (id.Length == 0)
        {
            return new(
                "",
                "Off",
                AgentExecutionKind.Unavailable,
                null,
                [],
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                UnavailableReason: "No agent selected."
            );
        }

        var snap = Current();
        var provider = snap.Effective.Providers.FirstOrDefault(p =>
            p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
        );
        if (provider is null)
        {
            return new(
                id,
                id,
                AgentExecutionKind.Unavailable,
                null,
                [],
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                UnavailableReason: $"Provider '{id}' was not found."
            );
        }

        var displayName = string.IsNullOrWhiteSpace(provider.DisplayName)
            ? provider.Id
            : provider.DisplayName;
        if (provider.Enabled == false)
        {
            return new(
                provider.Id,
                displayName,
                AgentExecutionKind.Unavailable,
                null,
                [],
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                UnavailableReason: $"Provider '{displayName}' is disabled in shared agent settings."
            );
        }

        return ResolveAutoFixPlan(snap, provider);
    }

    private static AutoFixAgentPlan ResolveAutoFixPlan(Snapshot snap, AgentProviderConfig provider)
    {
        var displayName = string.IsNullOrWhiteSpace(provider.DisplayName)
            ? provider.Id
            : provider.DisplayName;
        var terminal = AgentModelCatalog.FindEnabledSurface(provider, AgentSurface.Terminal);
        var acp = AgentModelCatalog.FindEnabledSurface(provider, AgentSurface.Acp);
        var api = AgentModelCatalog.FindEnabledSurface(provider, AgentSurface.Api);

        var probedTerminal = terminal is null ? null : FindDiscovered(snap, provider.Id, terminal.Id);
        var cliFamily = InferCliFamily(provider, terminal, probedTerminal?.ExecutablePath);
        string? terminalUnavailableReason = null;

        if (terminal is not null && cliFamily is not null)
        {
            var env = AgentModelCatalog.GetMergedEnvironment(provider, AgentSurface.Terminal);
            var extra = CollectArguments(terminal.Launch?.ExtraArguments);
            var exe = ResolveExecutable(probedTerminal, terminal);
            if (probedTerminal is { IsAvailable: true } || !string.IsNullOrWhiteSpace(exe))
            {
                return new(
                    provider.Id,
                    displayName,
                    AgentExecutionKind.BuiltInCli,
                    exe,
                    [],
                    extra,
                    env,
                    CliFamily: cliFamily
                );
            }

            terminalUnavailableReason =
                probedTerminal?.InstallPlan?.DisplayText
                ?? $"{displayName} CLI is not installed or not found in PATH.";
        }

        if (acp is not null)
        {
            var probedAcp = FindDiscovered(snap, provider.Id, acp.Id);
            var env = AgentModelCatalog.GetMergedEnvironment(provider, AgentSurface.Acp);
            if (probedAcp is null or { IsAvailable: true })
            {
                return new(
                    provider.Id,
                    displayName,
                    AgentExecutionKind.Acp,
                    probedAcp?.ExecutablePath,
                    CollectArguments(acp.Launch?.Arguments),
                    CollectArguments(acp.Launch?.ExtraArguments),
                    env
                );
            }

            return new(
                provider.Id,
                displayName,
                AgentExecutionKind.Unavailable,
                probedAcp.ExecutablePath,
                [],
                [],
                env,
                UnavailableReason: probedAcp.InstallPlan?.DisplayText
                    ?? $"ACP provider '{displayName}' is unavailable."
            );
        }

        if (api is not null)
        {
            var probedApi = FindDiscovered(snap, provider.Id, api.Id);
            var env = AgentModelCatalog.GetMergedEnvironment(provider, AgentSurface.Api);
            if (probedApi is null or { IsAvailable: true })
            {
                return new(
                    provider.Id,
                    displayName,
                    AgentExecutionKind.Api,
                    null,
                    [],
                    [],
                    env
                );
            }

            return new(
                provider.Id,
                displayName,
                AgentExecutionKind.Unavailable,
                null,
                [],
                [],
                env,
                UnavailableReason: probedApi.InstallPlan?.DisplayText
                    ?? $"API provider '{displayName}' is missing a model or API key."
            );
        }

        if (terminal is not null && !snap.BuiltInIds.Contains(provider.Id))
        {
            var env = AgentModelCatalog.GetMergedEnvironment(provider, AgentSurface.Terminal);
            var exe = ResolveExecutable(probedTerminal, terminal);
            var args = CollectArguments(terminal.Launch?.Arguments);
            var extra = CollectArguments(terminal.Launch?.ExtraArguments);
            if (!string.IsNullOrWhiteSpace(exe) && probedTerminal is not { IsAvailable: false })
            {
                return new(
                    provider.Id,
                    displayName,
                    AgentExecutionKind.CustomCli,
                    exe,
                    args,
                    extra,
                    env
                );
            }

            return new(
                provider.Id,
                displayName,
                AgentExecutionKind.Unavailable,
                exe,
                args,
                extra,
                env,
                UnavailableReason: probedTerminal?.InstallPlan?.DisplayText
                    ?? $"Custom CLI '{displayName}' executable was not found."
            );
        }

        return new(
            provider.Id,
            displayName,
            AgentExecutionKind.Unavailable,
            probedTerminal?.ExecutablePath,
            [],
            [],
            AgentModelCatalog.GetMergedEnvironment(provider),
            CliFamily: cliFamily,
            UnavailableReason: terminalUnavailableReason
                ?? $"Provider '{displayName}' does not support unattended auto-fix (requires CLI, ACP, or API)."
        );
    }

    /// <summary>
    /// Builds the <c>sc-debug</c> stdio MCP server definition pointing at <c>SoftwareCrawlerMcp.exe</c>,
    /// so ACP and API auto-fix sessions can inspect and drive SoftwareCrawler directly.
    /// </summary>
    public static McpServerDefinition? BuildDebugMcpServer(string repositoryRoot)
    {
        foreach (
            var candidate in new[]
            {
                Path.Join(repositoryRoot, "bin", "SoftwareCrawlerMcp.exe"),
                Path.Join(AppContext.BaseDirectory, "SoftwareCrawlerMcp.exe"),
            }
        )
        {
            if (File.Exists(candidate))
                return new McpServerDefinition("sc-debug", new McpStdioCommand(candidate, []));
        }

        return null;
    }

    public static string SummaryText()
    {
        var snap = Current();
        var total = snap.Providers.Count;
        var available = snap.Providers.Count(p => p.IsAvailable);
        var t3Count = snap.Providers.Count(p => snap.T3ProviderIds.Contains(p.Id));
        var customCount = snap.Providers.Count(p =>
            !snap.BuiltInIds.Contains(p.Id) && !snap.T3ProviderIds.Contains(p.Id)
        );

        var details = new List<string>();
        if (t3Count > 0)
            details.Add($"{t3Count} T3 Code");
        if (customCount > 0)
            details.Add($"{customCount} custom");

        var extra = details.Count > 0 ? $" ({string.Join(", ", details)})" : "";
        return $"{available}/{total} available providers{extra}";
    }

    private static Snapshot BuildSnapshot()
    {
        var store = OpenSharedStore();
        var dir = SharedDirectory;
        var stamp = ComputeStamp(store);
        AgentRegistryConfig? sharedOverlay = null;
        try
        {
            sharedOverlay = store.Load();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"Could not load shared JeekTools agent config from {dir}: {ex.Message}");
        }

        var effectiveDiscoverT3 = sharedOverlay?.DiscoverT3Acp ?? true;
        var (baseline, t3Ids) = WindowsAgents.LoadBaseline(effectiveDiscoverT3);
        var effective =
            sharedOverlay is null
                ? baseline
                : AgentRegistryConfig.Merge(baseline, sharedOverlay);
        var runtime = WindowsAgents.Create(sharedStore: store, discoverT3Acp: true);

        IReadOnlyList<AgentProviderInfo> discovered;
        try
        {
            discovered = runtime.DiscoverAsync(forceRefresh: true).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"Could not probe JeekTools agent providers: {ex.Message}");
            discovered = [];
        }

        var builtInIds = AgentRegistryConfig
            .Defaults.Providers.Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var tempSnap = new Snapshot(
            dir,
            stamp,
            effectiveDiscoverT3,
            baseline,
            t3Ids,
            builtInIds,
            effective,
            runtime,
            discovered,
            []
        );

        var options = new List<AgentProviderOption>();
        foreach (var provider in OrderProviders(effective.Providers, t3Ids, builtInIds))
        {
            if (provider.Enabled == false)
                continue;

            var enabledSurfaces =
                provider.Surfaces?.Where(s => s.Enabled != false).ToArray() ?? [];
            if (enabledSurfaces.Length == 0)
                continue;

            var infos = discovered
                .Where(i => i.Provider.Id.Equals(provider.Id, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (provider.HideWhenUnavailable == true && !infos.Any(i => i.IsAvailable))
                continue;

            if (!SupportsAutoFixSurface(provider, enabledSurfaces, infos, builtInIds))
                continue;

            var plan = ResolveAutoFixPlan(tempSnap, provider);
            var badge = ResolveModeBadge(provider, enabledSurfaces, infos, builtInIds);
            var sourceLabel = t3Ids.Contains(provider.Id)
                ? "T3 Code"
                : !builtInIds.Contains(provider.Id)
                    ? "Custom"
                    : "";

            options.Add(
                new AgentProviderOption(
                    provider.Id,
                    string.IsNullOrWhiteSpace(provider.DisplayName)
                        ? provider.Id
                        : provider.DisplayName,
                    badge,
                    sourceLabel,
                    IsAvailable: plan.Kind != AgentExecutionKind.Unavailable,
                    UnavailableReason: plan.UnavailableReason,
                    ExecutionKind: plan.Kind,
                    CliFamily: plan.CliFamily,
                    ExecutablePath: plan.ExecutablePath
                )
            );
        }

        return tempSnap with { Providers = options };
    }

    private static bool SupportsAutoFixSurface(
        AgentProviderConfig provider,
        AgentSurfaceConfig[] enabledSurfaces,
        AgentProviderInfo[] infos,
        IReadOnlySet<string> builtInIds
    )
    {
        var terminal = enabledSurfaces.FirstOrDefault(s =>
            AgentModelCatalog.ResolveSurfaceKind(s) == AgentSurface.Terminal
        );
        if (terminal is not null)
        {
            var probedPath = infos
                .FirstOrDefault(i =>
                    i.Surface.Id.Equals(terminal.Id, StringComparison.OrdinalIgnoreCase)
                )
                ?.ExecutablePath;
            if (InferCliFamily(provider, terminal, probedPath) is not null)
                return true;
            if (!builtInIds.Contains(provider.Id))
                return true;
        }

        return enabledSurfaces.Any(s =>
            AgentModelCatalog.ResolveSurfaceKind(s) is AgentSurface.Acp or AgentSurface.Api
        );
    }

    private static string ResolveModeBadge(
        AgentProviderConfig provider,
        AgentSurfaceConfig[] enabledSurfaces,
        AgentProviderInfo[] infos,
        IReadOnlySet<string> builtInIds
    )
    {
        var terminal = enabledSurfaces.FirstOrDefault(s =>
            AgentModelCatalog.ResolveSurfaceKind(s) == AgentSurface.Terminal
        );
        if (terminal is not null)
        {
            var probedPath = infos
                .FirstOrDefault(i =>
                    i.Surface.Id.Equals(terminal.Id, StringComparison.OrdinalIgnoreCase)
                )
                ?.ExecutablePath;
            if (
                InferCliFamily(provider, terminal, probedPath) is not null
                || !builtInIds.Contains(provider.Id)
            )
                return "CLI";
        }

        if (
            enabledSurfaces.Any(s =>
                AgentModelCatalog.ResolveSurfaceKind(s) == AgentSurface.Acp
            )
        )
            return "ACP";
        if (
            enabledSurfaces.Any(s =>
                AgentModelCatalog.ResolveSurfaceKind(s) == AgentSurface.Api
            )
        )
            return "API";

        return "Agent";
    }

    private static IEnumerable<AgentProviderConfig> OrderProviders(
        IEnumerable<AgentProviderConfig> providers,
        IReadOnlySet<string> t3Ids,
        IReadOnlySet<string> builtInIds
    )
    {
        int Priority(string id) =>
            id.ToLowerInvariant() switch
            {
                "claude" => 0,
                "codex" => 1,
                "grok" => 2,
                "antigravity" => 3,
                _ when t3Ids.Contains(id) => 4,
                _ when !builtInIds.Contains(id) => 5,
                _ => 10,
            };

        return providers
            .OrderBy(p => Priority(p.Id))
            .ThenBy(
                p => string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName,
                StringComparer.OrdinalIgnoreCase
            );
    }

    internal static string? InferCliFamily(
        AgentProviderConfig provider,
        AgentSurfaceConfig? terminalSurface,
        string? probedExecutablePath
    )
    {
        if (AgentModelCatalog.InferCliFamily(provider, terminalSurface, probedExecutablePath) is { } known)
            return known;

        if (provider.Id.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
            return "antigravity";

        var terminal = terminalSurface ?? AgentModelCatalog.FindEnabledSurface(provider, AgentSurface.Terminal);
        if (terminal is null)
            return null;

        static bool IsAgyExecutable(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName))
                return false;
            var stem = Path.GetFileNameWithoutExtension(pathOrName.Trim().TrimEnd('/', '\\'));
            return stem.Equals("agy", StringComparison.OrdinalIgnoreCase);
        }

        if (
            IsAgyExecutable(probedExecutablePath)
            || IsAgyExecutable(terminal.Probe?.Command)
            || (terminal.Probe?.Paths?.Any(IsAgyExecutable) ?? false)
            || (terminal.Probe?.Executables?.Any(IsAgyExecutable) ?? false)
        )
            return "antigravity";

        return null;
    }

    private static string? ResolveExecutable(
        AgentProviderInfo? probed,
        AgentSurfaceConfig surface
    )
    {
        if (!string.IsNullOrWhiteSpace(probed?.ExecutablePath))
            return probed.ExecutablePath;
        if (!string.IsNullOrWhiteSpace(surface.Probe?.Command))
            return AgentModelCatalog.ExpandEnvironmentValue(surface.Probe.Command);
        return null;
    }

    private static AgentProviderInfo? FindDiscovered(
        Snapshot snap,
        string providerId,
        string surfaceId
    ) =>
        snap.Discovered.FirstOrDefault(i =>
            i.Provider.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase)
            && i.Surface.Id.Equals(surfaceId, StringComparison.OrdinalIgnoreCase)
        );

    private static IReadOnlyList<string> CollectArguments(string[]? args) =>
        args is { Length: > 0 }
            ? args.Where(a => !string.IsNullOrWhiteSpace(a)).ToArray()
            : [];
}
