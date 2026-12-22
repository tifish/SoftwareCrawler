using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Models;
using ZLogger;

namespace SoftwareCrawler.Services;

public enum UpdateCheckOutcome
{
    Available,
    UpToDate,
    Failed,
}

/// <summary>
/// Checks the fixed <c>latest</c> release on Tencent CNB / GitHub via <c>latest.json</c>,
/// downloads and verifies <c>SoftwareCrawler-win-x64.zip</c>, and delegates self-replacement
/// to the staged executable via <see cref="SelfUpdateApplier"/>.
/// </summary>
public static class AutoUpdateService
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AutoUpdateService));

    public const string AppExeName = "SoftwareCrawler.exe";
    public const string GitHubRepo = "tifish/SoftwareCrawler";
    public const string CnbRepo = "tifish-dev/SoftwareCrawler";
    public const string ReleaseTag = "latest";
    public const string ManifestFileName = "latest.json";
    public const string PackageFileName = "SoftwareCrawler-win-x64.zip";

    private static readonly string[] PreservedPrefixes =
    [
        "config/",
        "logs/",
        "cache/",
        "downloads/",
    ];

    private static readonly bool Disabled = DebugInstanceContext.IsDebugBuild;

    private static readonly string LocalAppRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SoftwareCrawler"
    );

    private static readonly AppUpdateClient Client = new(
        new UpdateOptions
        {
            Sources = UpdateSources.ForGitHubAndCnb(
                githubRepo: GitHubRepo,
                cnbRepo: CnbRepo,
                releaseTag: ReleaseTag,
                manifestFileName: ManifestFileName,
                packageFileName: PackageFileName
            ),
            AppExeName = AppExeName,
            StagingRoot = DebugInstanceContext.IsDebugBuild
                ? Path.GetFullPath(DebugInstanceContext.RuntimeTempRoot)
                : Path.Combine(LocalAppRoot, "Update"),
            PreferredSourceCachePath = Path.Combine(LocalAppRoot, "update-source.json"),
            UserAgent = $"SoftwareCrawler/{GetLocalCommitCount()}",
            Disabled = Disabled,
        }
    );

    private static UpdateCheckResult? _lastCheck;

    public static string DownloadUrl { get; private set; } = "";
    public static int LocalCommitCount { get; private set; }
    public static int RemoteCommitCount { get; private set; }
    public static string FailureReason { get; private set; } = "";

    public static int GetLocalCommitCount() => UpdateVersion.ReadEntryAssemblyMajor();

    /// <summary>The version shown in the UI; dev builds report themselves as such.</summary>
    public static string GetDisplayVersion()
    {
        var version = GetLocalCommitCount();
        return version <= 0 ? "dev build" : $"v{version}";
    }

    public static bool IsUpdatePayloadFile(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var prefix in PreservedPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    public static void CleanUp()
    {
        if (Disabled)
            return;

        Client.CleanUp(AppContext.BaseDirectory);
    }

    public static async Task<UpdateCheckOutcome> HasUpdateAsync(
        CancellationToken cancellationToken = default
    )
    {
        DownloadUrl = "";
        RemoteCommitCount = 0;
        FailureReason = "";
        _lastCheck = null;
        LocalCommitCount = GetLocalCommitCount();

        if (Disabled)
            return Fail("updates are disabled for this build");

        if (LocalCommitCount < 1)
            return Fail("local version unavailable (dev build?)");

        try
        {
            var result = await Client
                .CheckAsync(allowDevCheck: false, cancellationToken)
                .ConfigureAwait(false);
            if (result is null)
            {
                RemoteCommitCount = LocalCommitCount;
                Log.ZLogInformation($"Already up to date: local={LocalCommitCount}");
                return UpdateCheckOutcome.UpToDate;
            }

            _lastCheck = result;
            RemoteCommitCount = result.Manifest.Version;
            DownloadUrl = result.ManifestSource.PackageUrl;
            Log.ZLogInformation(
                $"Update available: local={LocalCommitCount}, remote={RemoteCommitCount}, prefer={DownloadUrl}"
            );
            return UpdateCheckOutcome.Available;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    public static async Task<string?> DownloadAndStageAsync(
        CancellationToken cancellationToken = default
    )
    {
        FailureReason = "";
        if (Disabled || _lastCheck is not { } check)
        {
            FailureReason = "remote version unknown; call HasUpdateAsync first";
            return null;
        }

        try
        {
            var (stagedExe, chosenSource) = await Client
                .DownloadAndStageAsync(check, progress: null, cancellationToken)
                .ConfigureAwait(false);
            DownloadUrl = chosenSource.PackageUrl;
            Log.ZLogInformation(
                $"Update staged at {stagedExe} (version {RemoteCommitCount}, mirror={DownloadUrl})"
            );
            return stagedExe;
        }
        catch (OperationCanceledException)
        {
            FailureReason = "download cancelled";
            return null;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            Log.ZLogError(ex, $"Failed to download and stage update");
            return null;
        }
    }

    public static bool LaunchInstall(string stagedExePath)
    {
        if (Disabled)
            return false;

        try
        {
            if (!File.Exists(stagedExePath))
            {
                FailureReason = $"staged executable not found: {stagedExePath}";
                Log.ZLogWarning($"{FailureReason}");
                return false;
            }

            var targetDir = AppContext.BaseDirectory;
            if (!SelfUpdateApplier.IsDirectoryWritable(targetDir))
            {
                FailureReason = $"program directory is not writable: {targetDir}";
                Log.ZLogWarning($"{FailureReason}");
                return false;
            }

            Log.ZLogInformation($"Launching self-update from {stagedExePath}");
            Client.LaunchApplyUpdate(stagedExePath, targetDir);
            return true;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            Log.ZLogError(ex, $"Failed to launch updater");
            return false;
        }
    }

    public static TimeSpan? GetCheckInterval(UpdateCheckFrequency frequency) =>
        frequency switch
        {
            UpdateCheckFrequency.EverySixHours => TimeSpan.FromHours(6),
            UpdateCheckFrequency.Daily => TimeSpan.FromDays(1),
            UpdateCheckFrequency.Weekly => TimeSpan.FromDays(7),
            _ => null,
        };

    public static async Task<bool> CheckAndInstallAsync(
        CancellationToken cancellationToken = default
    )
    {
        var outcome = await HasUpdateAsync(cancellationToken).ConfigureAwait(false);
        if (outcome != UpdateCheckOutcome.Available)
            return false;

        var staged = await DownloadAndStageAsync(cancellationToken).ConfigureAwait(false);
        if (staged is null)
        {
            Log.ZLogWarning($"Update staging failed: {FailureReason}");
            return false;
        }

        return LaunchInstall(staged);
    }

    private static UpdateCheckOutcome Fail(string reason)
    {
        FailureReason = reason;
        Log.ZLogWarning($"Update check failed: {reason}");
        return UpdateCheckOutcome.Failed;
    }
}
