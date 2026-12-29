using System.Text;
using JeekTools.Agents;

namespace SoftwareCrawler.Services;

/// <summary>One item an automatic round could not download, as the agent is told about it.</summary>
public sealed record AutoFixFailure(
    string Name,
    string WebPage,
    string Status,
    string ErrorMessage,
    DateTime? LastChecked
);

/// <summary>Everything the agent's brief is written from.</summary>
public sealed record AutoFixContext(
    string Trigger,
    DateTime FinishedAt,
    IReadOnlyList<AutoFixFailure> Failures,
    string RepositoryRoot,
    string ClientExecutable,
    int ClientProcessId,
    bool ClientIsDebugBuild,
    string SoftwareListPath,
    string LogPath,
    string RestartCommand
);

/// <summary>
/// The decisions behind <see cref="AutoFixService"/> that need no process and no
/// window: which failures are worth an agent's time, which providers to try in order,
/// how each CLI is started, and what it is told. Kept pure so the tests can pin them down.
/// </summary>
public static class AutoFixPlanner
{
    /// <summary>
    /// How long an item handed to an agent stays off the list while it keeps failing.
    /// The frequent sweep comes round every few minutes; without this, a site the
    /// agent could not fix would start a fresh session every time it failed again.
    /// A success clears the item early, so a new breakage is reported at once.
    /// </summary>
    public static readonly TimeSpan HandOffCooldown = TimeSpan.FromHours(24);

    /// <summary>
    /// The failures not already given to an agent within the cooldown, in the order
    /// they failed.
    /// </summary>
    public static List<string> SelectForHandOff(
        IEnumerable<string> failedNames,
        IReadOnlyDictionary<string, DateTime> handedOff,
        DateTime now
    ) =>
        failedNames
            .Distinct(StringComparer.Ordinal)
            .Where(name =>
                !handedOff.TryGetValue(name, out var at) || now - at >= HandOffCooldown
            )
            .ToList();

    /// <summary>
    /// Ordered, deduplicated provider IDs to attempt: primary first, followed by fallbacks.
    /// Empty when auto-fix is disabled (no primary provider).
    /// </summary>
    public static List<string> BuildCandidateChain(
        string? primaryProviderId,
        IEnumerable<string>? fallbackProviderIds = null
    )
    {
        var primary = AgentCatalogService.NormalizeProviderId(primaryProviderId);
        if (primary.Length == 0)
            return [];

        var chain = new List<string> { primary };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary };

        if (fallbackProviderIds is not null)
        {
            foreach (var raw in fallbackProviderIds)
            {
                var id = AgentCatalogService.NormalizeProviderId(raw);
                if (id.Length > 0 && seen.Add(id))
                    chain.Add(id);
            }
        }

        return chain;
    }

    /// <summary>
    /// The command line, for cmd.exe, that runs a CLI agent unattended on the brief in
    /// <paramref name="promptPath"/>. Each one runs with every permission granted:
    /// nobody is there to approve a step, and the job ends in a push.
    /// </summary>
    public static string BuildCliCommand(
        AutoFixAgentPlan plan,
        string promptPath,
        string repositoryRoot,
        string? model = null,
        string? effort = null
    )
    {
        if (plan.Kind is not (AgentExecutionKind.BuiltInCli or AgentExecutionKind.CustomCli))
            throw new ArgumentOutOfRangeException(
                nameof(plan),
                plan.Kind,
                $"Plan '{plan.ProviderId}' is not a CLI plan ({plan.Kind})."
            );

        var mcpAdapter = Path.Join(repositoryRoot, "bin", "SoftwareCrawlerMcp.exe");
        var modelArgs = AgentModelCatalog.BuildCliArguments(plan.CliFamily, model, effort);
        var extraArgs = FormatArgs(modelArgs.Concat(plan.ExtraArguments));

        if (plan.Kind == AgentExecutionKind.CustomCli)
            return BuildCustomCliCommand(plan, promptPath, repositoryRoot, extraArgs);

        var family = plan.CliFamily?.ToLowerInvariant();
        var executable = FormatExecutable(plan.ExecutablePath, family);

        return family switch
        {
            // The project's .mcp.json is passed explicitly: a print-mode session does
            // not stop to ask whether a project server may be trusted.
            "claude" =>
                $"{executable} -p --dangerously-skip-permissions --mcp-config \"{Path.Join(repositoryRoot, ".mcp.json")}\"{extraArgs} < \"{promptPath}\"",
            // Codex reads only its own config.toml, so the Debug MCP adapter is
            // registered for this session on the command line. '-' reads the brief
            // from stdin.
            "codex" =>
                $"{executable} exec --dangerously-bypass-approvals-and-sandbox -C \"{repositoryRoot}\" "
                    + $"-c \"mcp_servers.sc-debug.command='{mcpAdapter}'\"{extraArgs} - < \"{promptPath}\"",
            // Grok Build TUI picks up the project's .mcp.json on its own.
            "grok" =>
                $"{executable} --always-approve --cwd \"{repositoryRoot}\" --prompt-file \"{promptPath}\"{extraArgs}",
            // Antigravity CLI loads workspace MCP servers from .agents/mcp_config.json
            // and expects the prompt as a -p string argument rather than stdin.
            "antigravity" => BuildAntigravityCommand(executable, promptPath, FormatArgs(plan.ExtraArguments)),
            _ => throw new ArgumentOutOfRangeException(
                nameof(plan),
                plan.CliFamily,
                $"Unsupported CLI family '{plan.CliFamily}'."
            ),
        };
    }

    /// <summary>Human-readable execution preview for CLI, ACP, and API plans.</summary>
    public static string FormatPreviewSummary(
        AutoFixAgentPlan plan,
        string promptPath,
        string repositoryRoot,
        string? model = null,
        string? effort = null
    )
    {
        var sb = new StringBuilder();
        sb.Append($"Provider: {plan.DisplayName} ({plan.ProviderId}) [{plan.Kind}]");
        if (!string.IsNullOrWhiteSpace(model))
            sb.Append($", model={model}");
        if (!string.IsNullOrWhiteSpace(effort))
            sb.Append($", effort={effort}");
        sb.AppendLine();

        switch (plan.Kind)
        {
            case AgentExecutionKind.BuiltInCli:
            case AgentExecutionKind.CustomCli:
                sb.AppendLine(
                    $"Command: {BuildCliCommand(plan, promptPath, repositoryRoot, model, effort)}"
                );
                break;

            case AgentExecutionKind.Acp:
            case AgentExecutionKind.Api:
            {
                var mode = plan.Kind == AgentExecutionKind.Acp ? "ACP" : "API";
                var mcp = AgentCatalogService.BuildDebugMcpServer(repositoryRoot);
                sb.AppendLine(
                    $"Execution: JeekTools {mode} session (autoApproveAll=true, workspace=\"{repositoryRoot}\", mcp={(mcp is null ? "none" : mcp.Name)})"
                );
                break;
            }

            default:
                sb.AppendLine($"Unavailable: {plan.UnavailableReason ?? "Provider is unavailable."}");
                break;
        }

        if (plan.Environment.Count > 0)
            sb.AppendLine(
                $"Environment overrides: {string.Join(", ", plan.Environment.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))}"
            );

        return sb.ToString().TrimEnd();
    }

    private static string BuildAntigravityCommand(
        string executable,
        string promptPath,
        string extraArgs
    )
    {
        var promptFolder = Path.GetDirectoryName(promptPath);
        var addDir = string.IsNullOrEmpty(promptFolder)
            ? ""
            : $" --add-dir \"{(promptFolder.EndsWith('\\') ? promptFolder + "\\" : promptFolder)}\"";
        return $"{executable} --dangerously-skip-permissions --disable-slash-commands{addDir}{extraArgs} "
            + $"-p \"Read and follow the instructions in {promptPath}.\"";
    }

    private static string BuildCustomCliCommand(
        AutoFixAgentPlan plan,
        string promptPath,
        string repositoryRoot,
        string extraArgs
    )
    {
        var executable = FormatExecutable(plan.ExecutablePath, null);
        var hasPromptToken = false;
        var resolvedArgs = new List<string>(plan.Arguments.Count);
        foreach (var raw in plan.Arguments)
        {
            var expanded = raw
                .Replace("{workspace}", repositoryRoot, StringComparison.OrdinalIgnoreCase);
            if (expanded.Contains("{prompt}", StringComparison.OrdinalIgnoreCase))
            {
                hasPromptToken = true;
                expanded = expanded.Replace("{prompt}", promptPath, StringComparison.OrdinalIgnoreCase);
            }
            resolvedArgs.Add(expanded);
        }

        var argsText = FormatArgs(resolvedArgs);
        return hasPromptToken
            ? $"{executable}{argsText}{extraArgs}"
            : $"{executable}{argsText}{extraArgs} {FormatCmdArgument(promptPath)}";
    }

    private static string FormatExecutable(string? executablePath, string? family)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
            return FormatCmdArgument(executablePath.Trim());

        var fallback = family switch
        {
            "claude" => "claude",
            "codex" => "codex",
            "grok" => "grok",
            "antigravity" => "agy",
            _ => throw new InvalidOperationException("No executable path configured for custom CLI."),
        };

        return FormatCmdArgument(fallback);
    }

    private static string FormatArgs(IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
                continue;
            sb.Append(' ');
            sb.Append(FormatCmdArgument(arg));
        }

        return sb.ToString();
    }

    internal static string FormatCmdArgument(string value)
    {
        if (
            value.Length > 0
            && !value.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^')
        )
            return value;

        var escaped = value.Replace("\"", "\\\"");
        if (escaped.EndsWith('\\'))
            escaped += "\\";
        return $"\"{escaped}\"";
    }

    /// <summary>
    /// The brief. The agent starts cold and nobody answers its questions, so this
    /// carries what it cannot find out alone — which round, which items, which copy
    /// of the client — and leaves how to debug to AGENTS.md, which it reads anyway.
    /// </summary>
    public static string BuildPrompt(AutoFixContext context)
    {
        var sb = new StringBuilder();

        sb.AppendLine(
            "You were launched by SoftwareCrawler because an automatic download round had failures. "
                + "You run unattended: nobody will answer questions or approve anything, so make your "
                + "own decisions and finish on your own."
        );
        sb.AppendLine();

        sb.AppendLine("## What failed");
        sb.AppendLine();
        sb.AppendLine(
            $"Round: {context.Trigger}, finished {context.FinishedAt:yyyy-MM-dd HH:mm}. "
                + $"{context.Failures.Count} item(s) failed:"
        );
        sb.AppendLine();
        foreach (var failure in context.Failures)
        {
            sb.AppendLine($"- **{failure.Name}**");
            sb.AppendLine($"  - Web page: {failure.WebPage}");
            sb.AppendLine($"  - Status: {failure.Status}");
            sb.AppendLine(
                $"  - Error: {(string.IsNullOrWhiteSpace(failure.ErrorMessage) ? "(none recorded)" : failure.ErrorMessage)}"
            );
            sb.AppendLine(
                $"  - Last successful check: {failure.LastChecked?.ToString("yyyy-MM-dd HH:mm") ?? "never recorded"}"
            );
        }
        sb.AppendLine();

        sb.AppendLine("## The client that ran it");
        sb.AppendLine();
        sb.AppendLine($"- Repository: {context.RepositoryRoot}");
        sb.AppendLine(
            $"- Executable: {context.ClientExecutable} "
                + $"({(context.ClientIsDebugBuild ? "Debug" : "Release")} build, pid {context.ClientProcessId}, "
                + "resident in the notification area)"
        );
        sb.AppendLine($"- Software list it reads: {context.SoftwareListPath}");
        sb.AppendLine($"- Its log: {context.LogPath} (search it for the item names)");
        sb.AppendLine(
            context.ClientIsDebugBuild
                ? "- Debug MCP: available as the `sc-debug` server (bin\\SoftwareCrawlerMcp.exe), connected to that client."
                : "- Debug MCP: this client is a Release build and does not listen; build and run the Debug "
                    + "copy in the repository to verify."
        );
        sb.AppendLine();

        sb.AppendLine("## What to do");
        sb.AppendLine();
        sb.AppendLine(
            "1. Read AGENTS.md first and follow its rules; docs/Requirements.md and docs/Architecture.md "
                + "explain the recipe fields and the download pipeline."
        );
        sb.AppendLine(
            "2. Find the cause of each failure from the log and the Debug MCP (`download_probe` checks an "
                + "item without keeping the file, `page_state` tells a slow page from a wrong XPath). A failure "
                + "is not necessarily a broken recipe: rule out a site that is down, the network, the proxy and "
                + "an unreachable download directory first, and do not change a recipe for a transient failure."
        );
        sb.AppendLine(
            "3. Fix what is broken: usually the item's recipe in the software list, sometimes the code. Verify "
                + "every fix with `download_probe` until it reports HasUpdate or SameFileAlreadyDownloaded. "
                + "Whenever you rebuild and relaunch the client to test, use `Run.cmd Debug --tray`, so no window "
                + "appears on the user's desktop."
        );
        sb.AppendLine("4. If you changed code, run the tests (stop the client first, as AGENTS.md says).");
        sb.AppendLine(
            "5. The working tree may hold the user's own uncommitted work. Never revert, stash or commit it: "
                + "stage only your own changes, and if a file you fixed also has their edits, stage only your "
                + "hunks. Commit with a brief English message as AGENTS.md says, then `git pull --rebase` and "
                + "`git push`. If nothing needed fixing, commit nothing."
        );
        sb.AppendLine(
            "6. Last, always — even if you changed nothing — restart the client so the latest build is the one "
                + "running, detached from your session:"
        );
        sb.AppendLine();
        sb.AppendLine($"   {context.RestartCommand}");
        sb.AppendLine();
        sb.AppendLine(
            "7. Finish with a short summary: for each item, the cause, what you changed, and whether the fix "
                + "is verified."
        );

        return sb.ToString();
    }
}
