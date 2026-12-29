using System.Text.Json.Serialization;
using JeekTools;

namespace SoftwareCrawler.Models;

/// <summary>Application color theme preference (matches legacy WinForms enum names for seamless JSON compatibility).</summary>
public enum AppColorMode
{
    System,
    Classic,
    Dark,
}

/// <summary>How often the app checks GitHub for a newer release.</summary>
public enum UpdateCheckFrequency
{
    Never,
    EverySixHours,
    Daily,
    Weekly,
}

/// <summary>Model and reasoning/thinking effort choice for a specific AI agent provider.</summary>
public sealed class AgentModelChoice
{
    public string? Model { get; set; }
    public string? Effort { get; set; }

    [JsonIgnore]
    public bool IsDefault => string.IsNullOrWhiteSpace(Model) && string.IsNullOrWhiteSpace(Effort);
}

/// <summary>
/// Settings bound to this machine: local paths and the local proxy endpoint.
/// Always stored in %LOCALAPPDATA%\SoftwareCrawler\Config, never roamed.
/// </summary>
public class MachineAppSettings
{
    public StorageLocation StorageLocation { get; set; } = StorageLocation.UserDirectory;
    public string? CustomStoragePath { get; set; }

    public string Proxy { get; set; } = "";
    public string ExternalJavascriptEditor { get; set; } = "";
    public string DefaultDownloadDirectory { get; set; } = "";

    /// <summary>
    /// Whether an HKCU Run entry launches the app into the tray at logon. Mirrors
    /// the registry rather than driving it — StartupService reads the actual entry,
    /// since Task Manager can turn it off behind our back.
    /// </summary>
    public bool RunAtStartup { get; set; }

    /// <summary>
    /// Primary JeekTools agent provider ID that fixes what an automatic round could not download
    /// (empty disables auto-fix). Machine-local: which CLIs and T3 Code providers exist is a fact
    /// about this computer.
    /// </summary>
    public string AutoFixAgentId { get; set; } = "";

    /// <summary>
    /// Per-provider model and reasoning/thinking effort choices for auto-fix.
    /// Missing or empty entries use the provider's own default.
    /// </summary>
    public Dictionary<string, AgentModelChoice> AutoFixAgentModels { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ordered fallback provider IDs tried automatically when <see cref="AutoFixAgentId"/>
    /// is unavailable at launch time.
    /// </summary>
    public List<string> AutoFixFallbackAgents { get; set; } = [];

    /// <summary>
    /// Maximum runtime in minutes for an auto-fix session before it is stopped and the
    /// download scheduler resumes (default 120 minutes).
    /// </summary>
    public int AutoFixTimeoutMinutes { get; set; } = 120;

    /// <summary>
    /// The git checkout the agent works in. Empty means the checkout this copy was
    /// built from, which is where a Debug build runs.
    /// </summary>
    public string AutoFixRepository { get; set; } = "";
}

/// <summary>
/// Machine-independent preferences. Stored in the Config folder of the active
/// storage location (AppData / portable / custom).
/// </summary>
public class RoamingAppSettings
{
    public int DownloadRetryCount { get; set; } = 5;
    public int DownloadRetryInterval { get; set; } = 3;
    public int LoadPageEndTimeout { get; set; } = 60;
    public int TryClickCount { get; set; } = 10;
    public int TryClickInterval { get; set; } = 1;
    public int StartDownloadTimeout { get; set; } = 60;
    public int DownloadTimeout { get; set; } = 900;
    public AppColorMode ColorMode { get; set; } = AppColorMode.System;
    public bool CheckUpdateOnStartup { get; set; } = true;
    public UpdateCheckFrequency UpdateCheckFrequency { get; set; } = UpdateCheckFrequency.Daily;

    /// <summary>
    /// Times of day, "HH:mm", at which the resident scheduler downloads every
    /// enabled item. Empty means no scheduled full run. These replace the Windows
    /// scheduled task the app used to register: a resident instance holds the
    /// single-instance lock, so an external task would only ever be turned away.
    /// </summary>
    public List<string> ScheduledDownloadTimes { get; set; } =
        ["00:00", "08:00", "13:00", "18:30"];

    /// <summary>
    /// How often items marked <see cref="SoftwareItem.FrequentCheck"/> are checked,
    /// in minutes.
    /// </summary>
    public int FrequentCheckIntervalMinutes { get; set; } = 10;
}

/// <summary>
/// The two settings files as the single flat view the app reads. Each property
/// forwards to whichever file owns it rather than holding a copy, so there is
/// nothing to keep in step: adding a setting means adding it to one of the two
/// classes above and forwarding it here, and forgetting the second half is a
/// compile error at the call site rather than a value that silently vanishes.
/// </summary>
public class AppSettings
{
    public AppSettings()
        : this(new MachineAppSettings(), new RoamingAppSettings()) { }

    public AppSettings(MachineAppSettings machine, RoamingAppSettings roaming)
    {
        Machine = machine;
        Roaming = roaming;
    }

    [JsonIgnore]
    public MachineAppSettings Machine { get; }

    [JsonIgnore]
    public RoamingAppSettings Roaming { get; }

    // Machine-local
    public StorageLocation StorageLocation
    {
        get => Machine.StorageLocation;
        set => Machine.StorageLocation = value;
    }
    public string? CustomStoragePath
    {
        get => Machine.CustomStoragePath;
        set => Machine.CustomStoragePath = value;
    }
    public string Proxy
    {
        get => Machine.Proxy;
        set => Machine.Proxy = value;
    }
    public string ExternalJavascriptEditor
    {
        get => Machine.ExternalJavascriptEditor;
        set => Machine.ExternalJavascriptEditor = value;
    }
    public string DefaultDownloadDirectory
    {
        get => Machine.DefaultDownloadDirectory;
        set => Machine.DefaultDownloadDirectory = value;
    }
    public bool RunAtStartup
    {
        get => Machine.RunAtStartup;
        set => Machine.RunAtStartup = value;
    }
    public string AutoFixAgentId
    {
        get => Machine.AutoFixAgentId;
        set => Machine.AutoFixAgentId = value;
    }
    public Dictionary<string, AgentModelChoice> AutoFixAgentModels
    {
        get => Machine.AutoFixAgentModels;
        set => Machine.AutoFixAgentModels = value;
    }
    public List<string> AutoFixFallbackAgents
    {
        get => Machine.AutoFixFallbackAgents;
        set => Machine.AutoFixFallbackAgents = value;
    }
    public int AutoFixTimeoutMinutes
    {
        get => Machine.AutoFixTimeoutMinutes;
        set => Machine.AutoFixTimeoutMinutes = value;
    }
    public string AutoFixRepository
    {
        get => Machine.AutoFixRepository;
        set => Machine.AutoFixRepository = value;
    }

    public AgentModelChoice? GetAutoFixModelChoice(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return null;
        return Machine.AutoFixAgentModels.TryGetValue(providerId.Trim(), out var choice)
            ? choice
            : null;
    }

    // Roaming
    public int DownloadRetryCount
    {
        get => Roaming.DownloadRetryCount;
        set => Roaming.DownloadRetryCount = value;
    }
    public int DownloadRetryInterval
    {
        get => Roaming.DownloadRetryInterval;
        set => Roaming.DownloadRetryInterval = value;
    }
    public int LoadPageEndTimeout
    {
        get => Roaming.LoadPageEndTimeout;
        set => Roaming.LoadPageEndTimeout = value;
    }
    public int TryClickCount
    {
        get => Roaming.TryClickCount;
        set => Roaming.TryClickCount = value;
    }
    public int TryClickInterval
    {
        get => Roaming.TryClickInterval;
        set => Roaming.TryClickInterval = value;
    }
    public int StartDownloadTimeout
    {
        get => Roaming.StartDownloadTimeout;
        set => Roaming.StartDownloadTimeout = value;
    }
    public int DownloadTimeout
    {
        get => Roaming.DownloadTimeout;
        set => Roaming.DownloadTimeout = value;
    }
    public AppColorMode ColorMode
    {
        get => Roaming.ColorMode;
        set => Roaming.ColorMode = value;
    }
    public bool CheckUpdateOnStartup
    {
        get => Roaming.CheckUpdateOnStartup;
        set => Roaming.CheckUpdateOnStartup = value;
    }
    public UpdateCheckFrequency UpdateCheckFrequency
    {
        get => Roaming.UpdateCheckFrequency;
        set => Roaming.UpdateCheckFrequency = value;
    }
    public List<string> ScheduledDownloadTimes
    {
        get => Roaming.ScheduledDownloadTimes;
        set => Roaming.ScheduledDownloadTimes = value;
    }
    public int FrequentCheckIntervalMinutes
    {
        get => Roaming.FrequentCheckIntervalMinutes;
        set => Roaming.FrequentCheckIntervalMinutes = value;
    }
}
