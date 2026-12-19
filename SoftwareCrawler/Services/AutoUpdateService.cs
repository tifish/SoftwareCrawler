using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using JeekTools;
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

public sealed record UpdateDownloadProgress(
    int MirrorIndex,
    int MirrorCount,
    long ReceivedBytes,
    long? TotalBytes,
    double BytesPerSecond
);

/// <summary>
/// Checks GitHub Releases (<c>latest_release</c>) for a newer build via <c>version.txt</c>,
/// downloads and stages <c>SoftwareCrawler.zip</c>, and launches <c>AutoUpdate.ps1</c>
/// to swap files and restart.
/// </summary>
public static class AutoUpdateService
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AutoUpdateService));

    private const string AppExeName = "SoftwareCrawler.exe";
    private const string UpdateScriptName = "AutoUpdate.ps1";
    private const string UserAgent = "SoftwareCrawler-Updater/1.0";
    private const string ReleaseBase =
        "https://github.com/tifish/SoftwareCrawler/releases/download/latest_release";
    private const string ReleaseZipUrl = $"{ReleaseBase}/SoftwareCrawler.zip";
    private const string VersionTxtUrl = $"{ReleaseBase}/version.txt";

    private static readonly TimeSpan VersionCheckTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SlowDownloadWindow = TimeSpan.FromSeconds(10);
    private const long MinimumDownloadBytesPerSecond = 512 * 1024;

    private static readonly bool Disabled = DebugInstanceContext.IsDebugBuild;
    private static int _preferredMirrorIndex = -1;

    public static string DownloadUrl { get; private set; } = ReleaseZipUrl;
    public static IReadOnlyList<string> DownloadUrls { get; private set; } = [ReleaseZipUrl];
    public static int LocalCommitCount { get; private set; }
    public static int RemoteCommitCount { get; private set; }
    public static string FailureReason { get; private set; } = "";

    private static string UpdateRoot =>
        DebugInstanceContext.IsDebugBuild
            ? Path.GetFullPath(DebugInstanceContext.RuntimeTempRoot)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SoftwareCrawler",
                "Update"
            );

    private static string PackageDir => Path.Combine(UpdateRoot, "package");
    private static string StagedVersionPath => Path.Combine(UpdateRoot, "version.txt");
    private static string StagedZipPath => Path.Combine(UpdateRoot, "SoftwareCrawler.zip");

    public static int GetLocalCommitCount()
    {
        try
        {
            return Assembly.GetEntryAssembly()?.GetName().Version?.Major ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>The version shown in the UI; dev builds report themselves as such.</summary>
    public static string GetDisplayVersion()
    {
        var version = GetLocalCommitCount();
        return version <= 0 ? "dev build" : version.ToString();
    }

    public static async Task<UpdateCheckOutcome> HasUpdateAsync()
    {
        DownloadUrls = OrderMirrors(GetMirrors(ReleaseZipUrl), _preferredMirrorIndex);
        DownloadUrl = DownloadUrls.Count > 0 ? DownloadUrls[0] : ReleaseZipUrl;
        RemoteCommitCount = 0;
        FailureReason = "";
        LocalCommitCount = GetLocalCommitCount();

        if (Disabled)
            return Fail("updates are disabled for this build");

        try
        {
            var remoteVersion = await DownloadFirstVersionTextAsync().ConfigureAwait(false);
            if (remoteVersion is null)
                return Fail("version.txt unavailable or invalid from all mirrors");

            RemoteCommitCount = remoteVersion.Value;

            if (LocalCommitCount < 1)
                return Fail("local version unavailable (dev build?)");

            if (RemoteCommitCount > LocalCommitCount)
            {
                Log.ZLogInformation(
                    $"Update available: local={LocalCommitCount}, remote={RemoteCommitCount}, prefer={DownloadUrl}"
                );
                return UpdateCheckOutcome.Available;
            }

            ClearUpdateRoot();
            Log.ZLogInformation(
                $"Already up to date: local={LocalCommitCount}, remote={RemoteCommitCount}"
            );
            return UpdateCheckOutcome.UpToDate;
        }
        catch (Exception ex)
        {
            return Fail($"exception: {ex.Message}");
        }
    }

    public static async Task<string?> DownloadAndStageAsync(
        IReadOnlyList<string>? urls = null,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        var reusable = TryGetReusableStagedPackageDir();
        if (reusable is not null)
            return reusable;

        if (RemoteCommitCount <= 0)
        {
            FailureReason = "remote version unknown; call HasUpdateAsync first";
            return null;
        }

        var zipPath = StagedZipPath;
        var packageDir = PackageDir;
        try
        {
            var mirrors = urls is not null
                ? urls.Where(url => !string.IsNullOrWhiteSpace(url))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : OrderMirrors(GetMirrors(ReleaseZipUrl), _preferredMirrorIndex);

            if (mirrors.Length == 0)
            {
                FailureReason = "no download URLs";
                return null;
            }

            DownloadUrls = mirrors;
            DownloadUrl = mirrors[0];

            ClearUpdateRoot();
            Directory.CreateDirectory(packageDir);

            var downloaded = false;
            var lastError = "";
            string? winnerUrl = null;
            string? fastestSlowUrl = null;
            double fastestSlowSpeed = 0;

            for (var i = 0; i <= mirrors.Length; i++)
            {
                var retrySlowMirror = i == mirrors.Length;
                if (retrySlowMirror && fastestSlowUrl is null)
                    break;
                var url = retrySlowMirror ? fastestSlowUrl! : mirrors[i];
                TryDelete(() => File.Delete(zipPath));

                var minimumSpeed =
                    mirrors.Length > 1 && !retrySlowMirror ? MinimumDownloadBytesPerSecond : 0;
                if (retrySlowMirror)
                {
                    Log.ZLogInformation(
                        $"All usable update mirrors are slow; retrying fastest observed: {url} ({fastestSlowSpeed / 1024:0} KB/s)"
                    );
                }

                try
                {
                    await DownloadFileAsync(
                            url,
                            zipPath,
                            minimumSpeed,
                            Array.IndexOf(mirrors, url),
                            mirrors.Length,
                            progress,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    downloaded = true;
                    winnerUrl = url;
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (ex is SlowDownloadException slow && slow.BytesPerSecond > fastestSlowSpeed)
                    {
                        fastestSlowUrl = url;
                        fastestSlowSpeed = slow.BytesPerSecond;
                    }
                    lastError = ex.Message;
                    Log.ZLogWarning($"Update download failed from {url}: {ex.Message}");
                }
            }

            if (!downloaded || winnerUrl is null)
            {
                FailureReason = $"download failed from all mirrors: {lastError}";
                Log.ZLogWarning($"Update download failed: {FailureReason}");
                ClearUpdateRoot();
                return null;
            }

            var defaultMirrors = GetMirrors(ReleaseZipUrl);
            var winnerIndex = Array.FindIndex(
                defaultMirrors,
                u => string.Equals(u, winnerUrl, StringComparison.OrdinalIgnoreCase)
            );
            if (winnerIndex >= 0)
                _preferredMirrorIndex = winnerIndex;
            DownloadUrl = winnerUrl;

            ZipFile.ExtractToDirectory(zipPath, packageDir, overwriteFiles: true);
            TryDelete(() => File.Delete(zipPath));

            if (!File.Exists(Path.Combine(packageDir, AppExeName)))
            {
                FailureReason = $"update package is missing {AppExeName}";
                Log.ZLogWarning($"Update download failed: {FailureReason}");
                ClearUpdateRoot();
                return null;
            }

            Directory.CreateDirectory(UpdateRoot);
            File.WriteAllText(StagedVersionPath, RemoteCommitCount.ToString());
            Log.ZLogInformation(
                $"Update prepared at {packageDir} (version {RemoteCommitCount}, mirror={winnerUrl})"
            );
            return packageDir;
        }
        catch (OperationCanceledException)
        {
            FailureReason = "download cancelled";
            ClearUpdateRoot();
            return null;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            Log.ZLogError(ex, $"Failed to download and stage update");
            ClearUpdateRoot();
            return null;
        }
    }

    public static bool LaunchInstall(string stagedPackageDir)
    {
        if (Disabled)
            return false;

        try
        {
            if (!File.Exists(Path.Combine(stagedPackageDir, AppExeName)))
            {
                Log.ZLogWarning($"Staged package is missing {AppExeName}: {stagedPackageDir}");
                return false;
            }

            var exePath = Environment.ProcessPath ?? Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(exePath))
                return false;

            var workDir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(workDir))
                return false;

            var scriptPath = Path.Combine(workDir, UpdateScriptName);
            if (!File.Exists(scriptPath))
            {
                Log.ZLogWarning($"Updater script not found: {scriptPath}");
                return false;
            }

            Log.ZLogInformation($"Launching updater for staged package {stagedPackageDir}");
            var args = new[]
            {
                "-NoProfile",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                scriptPath,
                stagedPackageDir,
            }.Select(v => "\"" + v.Replace("\"", "\\\"") + "\"");

            Process.Start(
                new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = string.Join(" ", args),
                    WorkingDirectory = workDir,
                    UseShellExecute = true,
                }
            );
            return true;
        }
        catch (Exception ex)
        {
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

    /// <summary>
    /// Checks for an update, downloads it, and hands it to the updater script.
    /// Returns true when the install was launched (the app is about to exit).
    /// </summary>
    public static async Task<bool> CheckAndInstallAsync(
        CancellationToken cancellationToken = default
    )
    {
        var outcome = await HasUpdateAsync().ConfigureAwait(false);
        if (outcome != UpdateCheckOutcome.Available)
            return false;

        var staged = await DownloadAndStageAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (staged is null)
        {
            Log.ZLogWarning($"Update staging failed: {FailureReason}");
            return false;
        }

        return LaunchInstall(staged);
    }

    private static string? TryGetReusableStagedPackageDir()
    {
        if (Disabled || RemoteCommitCount <= 0 || RemoteCommitCount <= LocalCommitCount)
            return null;

        var packageDir = PackageDir;
        if (!File.Exists(Path.Combine(packageDir, AppExeName)))
            return null;

        try
        {
            if (
                !File.Exists(StagedVersionPath)
                || !int.TryParse(File.ReadAllText(StagedVersionPath).Trim(), out var staged)
                || staged != RemoteCommitCount
            )
                return null;

            Log.ZLogInformation($"Reusing staged update at {packageDir} (version {staged})");
            return packageDir;
        }
        catch
        {
            return null;
        }
    }

    private static async Task DownloadFileAsync(
        string url,
        string destination,
        long minimumBytesPerSecond,
        int mirrorIndex,
        int mirrorCount,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headerCts.CancelAfter(DownloadIdleTimeout);
        using var response = await client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"
            );

        var totalBytes = response.Content.Headers.ContentLength;
        await using var stream = await response
            .Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var file = File.Open(
            destination,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None
        );

        var buffer = new byte[1024 * 1024];
        long received = 0;
        var stopwatch = Stopwatch.StartNew();
        long windowReceived = 0;
        var speedWindow = Stopwatch.StartNew();
        var lastReport = TimeSpan.FromMilliseconds(-200);

        while (true)
        {
            int read;
            try
            {
                read = await stream
                    .ReadAsync(buffer.AsMemory(), cancellationToken)
                    .AsTask()
                    .WaitAsync(DownloadIdleTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"No download data received for {DownloadIdleTimeout.TotalSeconds:0} seconds."
                );
            }

            if (read <= 0)
                break;

            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
            received += read;
            windowReceived += read;

            if (minimumBytesPerSecond > 0 && speedWindow.Elapsed >= SlowDownloadWindow)
            {
                var windowBytesPerSecond = windowReceived / speedWindow.Elapsed.TotalSeconds;
                if (windowBytesPerSecond < minimumBytesPerSecond)
                {
                    throw new SlowDownloadException(
                        windowBytesPerSecond,
                        $"Download speed stayed below {minimumBytesPerSecond / 1024} KB/s "
                            + $"for {SlowDownloadWindow.TotalSeconds:0} seconds "
                            + $"(current: {windowBytesPerSecond / 1024:0} KB/s)."
                    );
                }

                windowReceived = 0;
                speedWindow.Restart();
            }

            if (progress != null && (stopwatch.Elapsed - lastReport).TotalMilliseconds >= 200)
            {
                lastReport = stopwatch.Elapsed;
                var speed = received / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.1);
                progress.Report(
                    new UpdateDownloadProgress(mirrorIndex, mirrorCount, received, totalBytes, speed)
                );
            }
        }

        await file.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (totalBytes is > 0 && received < totalBytes)
            throw new InvalidOperationException(
                $"Download ended early: {received} of {totalBytes} bytes."
            );

        var finalSpeed = received / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.1);
        progress?.Report(
            new UpdateDownloadProgress(mirrorIndex, mirrorCount, received, totalBytes, finalSpeed)
        );
        Log.ZLogInformation(
            $"Downloaded {received} bytes from {url} in {stopwatch.Elapsed.TotalSeconds:0}s"
        );
    }

    private static async Task<int?> DownloadFirstVersionTextAsync()
    {
        var versionUrls = GetMirrors(VersionTxtUrl);
        using var cts = new CancellationTokenSource();
        var tasks = versionUrls.Select(url => DownloadVersionTextAsync(url, cts.Token)).ToList();

        try
        {
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(finished);
                var result = await finished.ConfigureAwait(false);
                if (result is null)
                    continue;

                cts.Cancel();
                return result;
            }
        }
        finally
        {
            cts.Cancel();
        }

        return null;
    }

    private static async Task<int?> DownloadVersionTextAsync(
        string versionUrl,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var client = new HttpClient { Timeout = VersionCheckTimeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            using var response = await client
                .GetAsync(versionUrl, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            var text = await response
                .Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            return int.TryParse(text.Trim(), out var remoteVersion) && remoteVersion > 0
                ? remoteVersion
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string[] GetMirrors(string url) =>
        [
            url,
            url.Replace("https://github.com/", "https://ghfast.top/https://github.com/"),
            url.Replace("https://github.com/", "https://gh-proxy.com/github.com/"),
        ];

    private static string[] OrderMirrors(string[] mirrors, int preferredIndex)
    {
        if (preferredIndex < 0 || preferredIndex >= mirrors.Length)
            return mirrors;

        return mirrors
            .Select((url, index) => (url, index))
            .OrderBy(x => x.index == preferredIndex ? 0 : 1)
            .ThenBy(x => x.index)
            .Select(x => x.url)
            .ToArray();
    }

    private static void ClearUpdateRoot()
    {
        var root = UpdateRoot;
        TryDelete(() =>
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        });
    }

    private static void TryDelete(Action delete)
    {
        try
        {
            delete();
        }
        catch { }
    }

    private static UpdateCheckOutcome Fail(string reason)
    {
        FailureReason = reason;
        Log.ZLogWarning($"Update check failed: {reason}");
        return UpdateCheckOutcome.Failed;
    }

    private sealed class SlowDownloadException(double bytesPerSecond, string message)
        : IOException(message)
    {
        public double BytesPerSecond { get; } = bytesPerSecond;
    }
}
