using JeekTools.Agents;
using SoftwareCrawler.Models;
using SoftwareCrawler.Services;

namespace SoftwareCrawler.Tests;

/// <summary>
/// The agent that fixes failed rounds runs with every permission and ends in a push,
/// so what decides whether it starts, which provider/model/effort/fallback chain it uses,
/// how it is started, and what it is told is pinned down here rather than discovered live.
/// </summary>
public class AutoFixPlannerTests
{
    private static readonly DateTime Now = new(2026, 10, 14, 8, 0, 0);

    private static AutoFixAgentPlan MakeBuiltInCliPlan(
        string id,
        string family,
        string? exe = null,
        IReadOnlyList<string>? extraArgs = null
    ) =>
        new(
            id,
            id,
            AgentExecutionKind.BuiltInCli,
            exe,
            [],
            extraArgs ?? [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            CliFamily: family
        );

    [Fact]
    public void AFailureNeverHandedOffIsHandedOff()
    {
        var selected = AutoFixPlanner.SelectForHandOff(
            ["WPS", "TIM"],
            new Dictionary<string, DateTime>(),
            Now
        );

        Assert.Equal(["WPS", "TIM"], selected);
    }

    /// <summary>
    /// The frequent sweep comes round every ten minutes. A site the agent could not
    /// fix must not start a fresh session every time it fails again.
    /// </summary>
    [Fact]
    public void AFailureHandedOffWithinTheCooldownIsNotHandedOffAgain()
    {
        var handedOff = new Dictionary<string, DateTime> { ["WPS"] = Now.AddMinutes(-10) };

        var selected = AutoFixPlanner.SelectForHandOff(["WPS", "TIM"], handedOff, Now);

        Assert.Equal(["TIM"], selected);
    }

    [Fact]
    public void AFailureIsHandedOffAgainOnceTheCooldownHasPassed()
    {
        var handedOff = new Dictionary<string, DateTime>
        {
            ["WPS"] = Now - AutoFixPlanner.HandOffCooldown,
        };

        Assert.Equal(["WPS"], AutoFixPlanner.SelectForHandOff(["WPS"], handedOff, Now));
    }

    [Fact]
    public void AnItemListedTwiceIsHandedOffOnce()
    {
        var selected = AutoFixPlanner.SelectForHandOff(
            ["WPS", "WPS"],
            new Dictionary<string, DateTime>(),
            Now
        );

        Assert.Equal(["WPS"], selected);
    }

    /// <summary>
    /// Nobody is there to approve a step, so each CLI family runs non-interactively with its
    /// approvals bypassed, reads the brief from the file, and can reach the Debug MCP.
    /// </summary>
    [Theory]
    [InlineData(
        "claude",
        "claude",
        "claude -p --dangerously-skip-permissions",
        @"--mcp-config ""D:\Repo\.mcp.json""",
        @"< ""D:\Logs\p.md"""
    )]
    [InlineData(
        "codex",
        "codex",
        "codex exec --dangerously-bypass-approvals-and-sandbox",
        @"mcp_servers.sc-debug.command='D:\Repo\bin\SoftwareCrawlerMcp.exe'",
        @"- < ""D:\Logs\p.md"""
    )]
    [InlineData(
        "grok",
        "grok",
        "grok --always-approve",
        @"--cwd ""D:\Repo""",
        @"--prompt-file ""D:\Logs\p.md"""
    )]
    [InlineData(
        "antigravity",
        "antigravity",
        "agy --dangerously-skip-permissions --disable-slash-commands",
        @"--add-dir ""D:\Logs""",
        @"-p ""Read and follow the instructions in D:\Logs\p.md."""
    )]
    public void EachBuiltInCliFamilyRunsUnattendedOnTheBrief(
        string providerId,
        string family,
        string start,
        string mcpOrFolder,
        string prompt
    )
    {
        var plan = MakeBuiltInCliPlan(providerId, family);
        var command = AutoFixPlanner.BuildCliCommand(plan, @"D:\Logs\p.md", @"D:\Repo");

        Assert.StartsWith(start, command);
        Assert.Contains(mcpOrFolder, command);
        Assert.Contains(prompt, command);
    }

    [Fact]
    public void BuiltInCliIncludesModelEffortExtraArgsAndQuotedExecutable()
    {
        var codexPlan = MakeBuiltInCliPlan(
            "codex_gamebuddy",
            "codex",
            exe: @"C:\Program Files\Codex\codex.exe",
            extraArgs: ["--full-auto"]
        );

        var cmd = AutoFixPlanner.BuildCliCommand(
            codexPlan,
            @"D:\Logs\p.md",
            @"D:\Repo",
            model: "gpt-5.4",
            effort: "xhigh"
        );

        Assert.StartsWith(@"""C:\Program Files\Codex\codex.exe"" exec", cmd);
        Assert.Contains("-m gpt-5.4", cmd);
        Assert.Contains("-c model_reasoning_effort=xhigh", cmd);
        Assert.Contains("--full-auto", cmd);

        var claudePlan = MakeBuiltInCliPlan("claude", "claude");
        var claudeCmd = AutoFixPlanner.BuildCliCommand(
            claudePlan,
            @"D:\Logs\p.md",
            @"D:\Repo",
            model: "claude-opus-4-6",
            effort: "max"
        );
        Assert.Contains("--model claude-opus-4-6", claudeCmd);
        Assert.Contains("--effort max", claudeCmd);
    }

    [Fact]
    public void CustomCliSubstitutesWorkspaceAndPromptTokens()
    {
        var plan = new AutoFixAgentPlan(
            "custom-cli",
            "My CLI",
            AgentExecutionKind.CustomCli,
            @"C:\Tools\my-agent.cmd",
            ["--cwd", "{workspace}", "--prompt-file", "{prompt}"],
            ["--yes"],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        );

        var cmd = AutoFixPlanner.BuildCliCommand(plan, @"D:\Logs\p.md", @"D:\Repo");

        Assert.Equal(@"C:\Tools\my-agent.cmd --cwd D:\Repo --prompt-file D:\Logs\p.md --yes", cmd);
    }

    [Fact]
    public void AntigravityOmitsAddDirWhenPromptHasNoFolder()
    {
        var plan = MakeBuiltInCliPlan("antigravity", "antigravity");
        var command = AutoFixPlanner.BuildCliCommand(plan, "p.md", @"D:\Repo");

        Assert.DoesNotContain("--add-dir", command);
        Assert.Contains(@"-p ""Read and follow the instructions in p.md.""", command);
    }

    [Fact]
    public void NonCliPlansCannotBuildCliCommand()
    {
        var acpPlan = new AutoFixAgentPlan(
            "nexus_agy",
            "Nexus Antigravity",
            AgentExecutionKind.Acp,
            null,
            [],
            [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        );

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AutoFixPlanner.BuildCliCommand(acpPlan, "p.md", @"D:\Repo")
        );
    }

    [Fact]
    public void CandidateChainDeduplicatesAndNormalizesPrimaryAndFallbacks()
    {
        var chain = AutoFixPlanner.BuildCandidateChain(
            "GrokBuild",
            ["grok", "Codex", "codex_gamebuddy", "CODEX", "nexus_agy", "None", ""]
        );

        Assert.Equal(["grok", "codex", "codex_gamebuddy", "nexus_agy"], chain);
        Assert.Empty(AutoFixPlanner.BuildCandidateChain("None", ["claude", "codex"]));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("None", "")]
    [InlineData("0", "")]
    [InlineData("ClaudeCode", "claude")]
    [InlineData("1", "claude")]
    [InlineData("Codex", "codex")]
    [InlineData("2", "codex")]
    [InlineData("GrokBuild", "grok")]
    [InlineData("3", "grok")]
    [InlineData("Antigravity", "antigravity")]
    [InlineData("4", "antigravity")]
    [InlineData("codex_gamebuddy", "codex_gamebuddy")]
    [InlineData("nexus_agy", "nexus_agy")]
    public void NormalizeProviderIdHandlesLegacyAndJeekToolsIds(string? input, string expected)
    {
        Assert.Equal(expected, AgentCatalogService.NormalizeProviderId(input));
    }

    [Fact]
    public void LegacyMachineSettingsAutoFixAgentMigratesToAutoFixAgentId()
    {
        var dir = Path.Combine(
            Path.GetTempPath(),
            "SoftwareCrawler.Tests",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(dir);
        try
        {
            var settingsPath = Path.Combine(dir, "settings.json");
            File.WriteAllText(
                settingsPath,
                """
                {
                  "Proxy": "127.0.0.1:1982",
                  "AutoFixAgent": "GrokBuild",
                  "AutoFixRepository": "D:\\Repo"
                }
                """
            );

            var service = new SettingsService(settingsPath);
            Assert.True(service.HasPendingMigration);
            Assert.Equal("grok", service.Settings.AutoFixAgentId);
            Assert.Equal(120, service.Settings.AutoFixTimeoutMinutes);

            Assert.True(service.SaveIfChanged());
            Assert.False(service.HasPendingMigration);

            var savedJson = File.ReadAllText(settingsPath);
            Assert.Contains("\"AutoFixAgentId\": \"grok\"", savedJson);
            Assert.DoesNotContain("\"AutoFixAgent\":", savedJson);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void SharedAgentConfigStoreCustomApiProviderIsDiscoveredWithModels()
    {
        var dir = Path.Combine(
            Path.GetTempPath(),
            "SoftwareCrawler.Tests",
            "Agents-" + Guid.NewGuid().ToString("N")
        );
        var previousDir = Environment.GetEnvironmentVariable(
            SharedAgentConfigStore.DirectoryEnvironmentVariable
        );
        try
        {
            Directory.CreateDirectory(dir);
            Environment.SetEnvironmentVariable(
                SharedAgentConfigStore.DirectoryEnvironmentVariable,
                dir
            );

            var store = SharedAgentConfigStore.Open(dir);
            store.Save(
                new AgentRegistryConfig
                {
                    DiscoverT3Acp = false,
                    Providers =
                    [
                        new AgentProviderConfig(
                            Id: "test-custom-api",
                            DisplayName: "Test Custom API",
                            Surfaces:
                            [
                                new AgentSurfaceConfig(
                                    Id: "api",
                                    Surface: AgentSurface.Api,
                                    DisplayName: "API",
                                    LaunchModes: [AgentLaunchMode.Api],
                                    Launch: new AgentLaunchConfig(
                                        Api: new AgentApiConfig(
                                            Protocol: AgentApiProtocol.OpenAiCompatible,
                                            BaseUrl: "https://example.invalid/v1",
                                            ApiKey: "sk-test-token",
                                            Model: "model-alpha",
                                            Models: ["model-alpha", "model-beta"]
                                        )
                                    )
                                ),
                            ]
                        ),
                    ],
                }
            );

            AgentCatalogService.Reload();

            var providers = AgentCatalogService.GetAvailableProviders();
            var custom = providers.FirstOrDefault(p => p.Id == "test-custom-api");
            Assert.NotNull(custom);
            Assert.Equal("API", custom.ModeBadge);
            Assert.Equal("Custom", custom.SourceLabel);
            Assert.True(custom.IsAvailable);

            var plan = AgentCatalogService.ResolveAutoFixPlan("test-custom-api");
            Assert.Equal(AgentExecutionKind.Api, plan.Kind);

            var models = AgentCatalogService.GetModels("test-custom-api");
            Assert.Equal(["model-alpha", "model-beta"], models.Select(m => m.Id).ToArray());

            var preview = AutoFixPlanner.FormatPreviewSummary(
                plan,
                @"D:\Logs\p.md",
                @"D:\Repo",
                model: "model-beta"
            );
            Assert.Contains("JeekTools API session", preview);
            Assert.Contains("model=model-beta", preview);
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                SharedAgentConfigStore.DirectoryEnvironmentVariable,
                previousDir
            );
            AgentCatalogService.Reload();
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    /// <summary>
    /// The agent starts cold: the brief has to name every failure with its error, the
    /// client it came from, and the exact command that restarts that client.
    /// </summary>
    [Fact]
    public void TheBriefCarriesTheFailuresTheClientAndTheRestartCommand()
    {
        var context = new AutoFixContext(
            "scheduled full run",
            Now,
            [
                new AutoFixFailure(
                    "WPS",
                    "https://www.wps.cn/",
                    "Failed",
                    "Timeout waiting for download",
                    Now.AddDays(-3)
                ),
                new AutoFixFailure("TIM", "https://office.qq.com/", "Failed", "", null),
            ],
            @"D:\Repo",
            @"D:\Repo\bin\SoftwareCrawler.exe",
            1234,
            true,
            @"D:\Repo\bin\Templates\Software.tab",
            @"D:\Repo\bin\Logs\SoftwareCrawler.log",
            @"powershell -File ""D:\Repo\bin\RestartClient.ps1"" -Configuration Debug"
        );

        var prompt = AutoFixPlanner.BuildPrompt(context);

        Assert.Contains("**WPS**", prompt);
        Assert.Contains("Timeout waiting for download", prompt);
        Assert.Contains("**TIM**", prompt);
        Assert.Contains("(none recorded)", prompt);
        Assert.Contains("never recorded", prompt);
        Assert.Contains("pid 1234", prompt);
        Assert.Contains(@"D:\Repo\bin\Templates\Software.tab", prompt);
        Assert.Contains(context.RestartCommand, prompt);
        Assert.Contains("git push", prompt);
        Assert.Contains("--tray", prompt);
    }

    [Fact]
    public void ABriefForAReleaseClientSaysTheDebugMcpIsNotThere()
    {
        var context = new AutoFixContext(
            "frequent check",
            Now,
            [new AutoFixFailure("WPS", "https://www.wps.cn/", "Failed", "x", null)],
            @"D:\Repo",
            @"C:\Programs\SoftwareCrawler\SoftwareCrawler.exe",
            1,
            false,
            @"C:\Programs\SoftwareCrawler\Config\Software.tab",
            @"C:\Programs\SoftwareCrawler\Logs\SoftwareCrawler.log",
            "restart"
        );

        Assert.Contains("Release build and does not listen", AutoFixPlanner.BuildPrompt(context));
    }
}
