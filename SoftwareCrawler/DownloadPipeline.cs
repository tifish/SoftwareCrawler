using System.Diagnostics;
using System.Net;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace SoftwareCrawler;

/// <summary>
/// One download attempt for one <see cref="SoftwareItem"/>: drive the page (or
/// fetch the URL directly), decide whether the file is worth downloading, put it
/// in place, and run whatever the item asks for afterwards.
///
/// Split out of <see cref="SoftwareItem"/>, which is the recipe and the status
/// the UI binds to; this is the machinery that acts on them. One instance runs
/// once - the per-attempt state below lives for exactly that long.
/// </summary>
internal sealed class DownloadPipeline(SoftwareItem softwareItem, bool testOnly)
{
    /// <summary>The item being downloaded: its recipe drives this, its status reflects it.</summary>
    private readonly SoftwareItem _item = softwareItem;

    /// <summary>
    /// The directory this attempt treats as the item's own: the file lands here,
    /// the metadata and the history are written from here, and the event scripts
    /// run here. Normally the item's download directory, but the second one takes
    /// the part over when the first cannot be reached.
    /// </summary>
    private string _primaryDirectory = string.Empty;

    /// <summary>
    /// The directory that gets a copy of the finished file, empty when there is
    /// none to give one to - either the item has no second directory, or the one
    /// it has could not be reached this time.
    /// </summary>
    private string _secondaryDirectory = string.Empty;

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DownloadPipeline));

    /// <summary>How one attempt ended, and whether trying again could help.</summary>
    internal enum DownloadOnceResult
    {
        Succeeded,
        FailedAndRetry,
        FailedAndNoRetry,
    }

    /// <summary>What the decision at the start of a transfer came to.</summary>
    private enum BeginDownloadResult
    {
        NoDownload,
        Failed,
        Downloaded,
        HasUpdate,
        Started,

        // The browser has not reported a size. A local file exists, so the
        // pipeline resolves Content-Length before treating that file as changed.
        NeedSize,
    }

    /// <summary>
    /// What an attempt has left to work with once both download directories have
    /// been tried: where the file goes, who gets a copy, and what was lost on the
    /// way. <see cref="Error"/> is set only when nothing usable is left.
    /// </summary>
    internal readonly record struct DirectoryResolution(
        string Primary,
        string Secondary,
        string? Skipped,
        string? Error
    );

    /// <summary>
    /// Settles which of the item's download directories an attempt can use.
    /// One of them being unreachable does not sink the attempt: the file goes to
    /// whichever one answered, and the other is left for a later run to find back.
    /// Losing the first one hands the whole job - file, metadata, scripts - to the
    /// second, so an item with two directories keeps working off either alone.
    /// </summary>
    internal static async Task<DirectoryResolution> ResolveDownloadDirectories(SoftwareItem item)
    {
        var primary = item.FinalDownloadDirectory;
        var secondary = item.DownloadDirectory2;

        var primaryError = await DownloadDirectoryAccess.EnsureExistsAsync(primary);
        var secondaryError =
            secondary.Length == 0
                ? null
                : await DownloadDirectoryAccess.EnsureExistsAsync(secondary);

        if (primaryError is null)
            return new DirectoryResolution(
                primary,
                secondaryError is null ? secondary : string.Empty,
                secondaryError is null ? null : $"Download directory 2 {secondaryError}",
                null
            );

        if (secondary.Length == 0)
            return new DirectoryResolution(
                string.Empty,
                string.Empty,
                null,
                $"Download directory {primaryError}"
            );

        if (secondaryError is not null)
            return new DirectoryResolution(
                string.Empty,
                string.Empty,
                null,
                $"Download directory {primaryError} Download directory 2 {secondaryError}"
            );

        return new DirectoryResolution(
            secondary,
            string.Empty,
            $"Download directory {primaryError}",
            null
        );
    }

    /// <summary>
    /// Takes the resolution above for this attempt.
    /// </summary>
    /// <returns>null once a directory is usable, otherwise why none is.</returns>
    private async Task<string?> TakeDownloadDirectories()
    {
        var resolution = await ResolveDownloadDirectories(_item);
        if (resolution.Error is not null)
            return resolution.Error;

        _primaryDirectory = resolution.Primary;
        _secondaryDirectory = resolution.Secondary;

        if (resolution.Skipped is not null)
        {
            // The attempt still counts as a success, so this only has the error
            // message to say it in - the one place the row shows free text.
            _item.ErrorMessage = $"Skipped: {resolution.Skipped}";
            Log.ZLogWarning($"{_item.Name}: skipped a download directory. {resolution.Skipped}");
        }

        return null;
    }

    public async Task<DownloadOnceResult> RunAsync()
    {
        // Initialize
        _item.UiSynchronizationContext = SynchronizationContext.Current;

        _item.Status = DownloadingStatus.CheckingDownloadDirectory;
        _item.ErrorMessage = string.Empty;

        if (string.IsNullOrEmpty(_item.FinalDownloadDirectory))
            return Failed("Download directory is empty.", DownloadOnceResult.FailedAndNoRetry);

        var directoryError = await TakeDownloadDirectories();
        if (directoryError is not null)
            return Failed(directoryError, DownloadOnceResult.FailedAndNoRetry);

        var suggestedFileName = string.Empty;
        var downloadFileSize = 0L;
        DateTime? downloadFileTime = null;
        var targetFilePath = string.Empty;
        var downloadedFilePath = string.Empty;
        var pendingLocalPath = string.Empty;
        var pendingDownloadUrl = string.Empty;
        var beginDownloadResult = BeginDownloadResult.NoDownload;
        var precheckArmed = false;
        var allowedNavigationUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? pendingPrecheckUrl = null;
        string? pendingPrecheckReferer = null;

        Browser.BeginDownloadHandler += OnBeginDownloadHandler;
        Browser.DownloadProgressHandler += OnDownloadProgressHandler;
        Browser.DownloadNavigationInterceptor = OnInterceptDownloadNavigation;

        // Download
        try
        {
            if (_item.DirectDownload)
                return await DirectDownloadOverHttp();

            await Browser.EnsureProxy(_item.EffectiveProxy);
            await Browser.ResetToBlankPage();

            // Access download page.
            await Browser.Load(_item.WebPage);

            // Click links, last link is the download link.
            var clickResult = await ClickAndTriggerDownload();
            if (clickResult != DownloadOnceResult.Succeeded)
                return clickResult;

            // Wait for download to start.
            _item.Status = DownloadingStatus.WaitingForDownload;
            var startDownloadTimeout =
                _item.StartDownloadTimeout > 0 ? _item.StartDownloadTimeout : Settings.StartDownloadTimeout;
            var waitDeadline = DateTime.UtcNow.AddSeconds(startDownloadTimeout);
            var retriedThroughProxy = false;
            while (beginDownloadResult == BeginDownloadResult.NoDownload)
            {
                if (_item.HasCancelled)
                    return DownloadOnceResult.FailedAndNoRetry;

                var precheckUrl = Interlocked.Exchange(ref pendingPrecheckUrl, null);
                if (!string.IsNullOrEmpty(precheckUrl))
                {
                    var precheckReferer = Interlocked.Exchange(ref pendingPrecheckReferer, null);
                    var precheckResult = await TryPrecheckNavigationDownloadAsync(
                        precheckUrl,
                        precheckReferer
                    );
                    if (_item.HasCancelled)
                        return DownloadOnceResult.FailedAndNoRetry;

                    if (
                        precheckResult is BeginDownloadResult.Downloaded
                        or BeginDownloadResult.HasUpdate
                        or BeginDownloadResult.Failed
                    )
                    {
                        beginDownloadResult = precheckResult;
                        break;
                    }

                    // Confirmed update or server did not answer HEAD cleanly: let WebView2
                    // proceed with the real navigation/download without intercepting again.
                    allowedNavigationUrls.Add(precheckUrl);
                    if (precheckResult == BeginDownloadResult.Started)
                    {
                        precheckArmed = false;
                        beginDownloadResult = BeginDownloadResult.NoDownload;
                    }

                    await Browser.Load(precheckUrl);
                    continue;
                }

                // The page loaded; the file host then reset the connection. A frequent
                // check does not retry the item, and the same direct path keeps failing,
                // so this attempt opens the page once more through the machine proxy.
                var fallbackProxy = retriedThroughProxy
                    ? null
                    : ProxyForTransportAttempt(2, _item.EffectiveProxy, Settings.Proxy);
                if (
                    IsBrowserTransportFailure(Browser.LastNavigationError)
                    && !string.IsNullOrWhiteSpace(fallbackProxy)
                    && !string.Equals(
                        fallbackProxy,
                        _item.EffectiveProxy,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    retriedThroughProxy = true;
                    precheckArmed = false;
                    allowedNavigationUrls.Clear();
                    Log.ZLogWarning(
                        $"Download {_item.Name}: navigation failed ({Browser.LastNavigationError}), retrying through the proxy"
                    );
                    await Browser.EnsureProxy(fallbackProxy);
                    await Browser.ResetToBlankPage();
                    await Browser.Load(_item.WebPage);
                    var retryClick = await ClickAndTriggerDownload();
                    if (retryClick != DownloadOnceResult.Succeeded)
                        return retryClick;

                    continue;
                }

                if (DateTime.UtcNow >= waitDeadline)
                    return Failed("Failed to start download.", DownloadOnceResult.FailedAndRetry);

                await Task.Delay(100);
            }

            // Do not download.
            switch (beginDownloadResult)
            {
                case BeginDownloadResult.Failed: // Failed to download
                    return DownloadOnceResult.FailedAndRetry;
                case BeginDownloadResult.Downloaded: // Same file already downloaded
                    return await Succeeded(DownloadingStatus.SameFileAlreadyDownloaded);
                case BeginDownloadResult.HasUpdate: // Has update but test only
                    return await Succeeded(DownloadingStatus.HasUpdate);
                case BeginDownloadResult.NeedSize:
                    if (_item.HasCancelled)
                        return DownloadOnceResult.FailedAndNoRetry;

                    // Same bytes: stop the transfer that already started and do not
                    // touch the file in the download directory.
                    if (await ResolveUnknownSizeAsCurrent(pendingDownloadUrl, pendingLocalPath))
                        return await Succeeded(DownloadingStatus.SameFileAlreadyDownloaded);

                    if (testOnly)
                    {
                        await AbandonStagedDownload();
                        return await Succeeded(DownloadingStatus.HasUpdate);
                    }

                    break;
            }

            // Wait for download to complete.
            _item.Status = DownloadingStatus.Downloading;
            if (!await Browser.WaitForDownloaded(TimeSpan.FromSeconds(Settings.DownloadTimeout)))
                return Failed("Failed to download file.", DownloadOnceResult.FailedAndRetry);

            return await Succeeded(DownloadingStatus.Downloaded);
        }
        catch (TimeoutException)
        {
            Browser.Cancel();
            return TransferTimedOut();
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Download {_item.Name} failed");
            return Failed(ex.Message, DownloadOnceResult.FailedAndNoRetry);
        }
        finally
        {
            if (!testOnly && !string.IsNullOrEmpty(downloadedFilePath))
                await DeleteStagedFile(downloadedFilePath);

            _item.UiSynchronizationContext = null;
            Browser.DownloadNavigationInterceptor = null;
            Browser.BeginDownloadHandler -= OnBeginDownloadHandler;
            Browser.DownloadProgressHandler -= OnDownloadProgressHandler;
        }

        bool OnInterceptDownloadNavigation(string url)
        {
            if (
                !ShouldPrecheckNavigationUrl(
                    url,
                    _item.WebPage,
                    _item.SaveAsFileName,
                    precheckArmed,
                    allowedNavigationUrls
                )
            )
                return false;

            if (Interlocked.CompareExchange(ref pendingPrecheckUrl, url, null) != null)
                return false;

            pendingPrecheckReferer = Browser.CurrentUrl;
            return true;
        }

        async Task<BeginDownloadResult> TryPrecheckNavigationDownloadAsync(
            string url,
            string? referer
        )
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                    _item.CancellationToken
                );
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                var headItem = await TryHeadDownloadItemAsync(
                    url,
                    _item.EffectiveProxy,
                    referer,
                    cts.Token
                );
                if (headItem == null)
                    return BeginDownloadResult.NoDownload;

                beginDownloadResult = BeginDownloadResult.NoDownload;
                OnBeginDownloadHandler(this, headItem);
                var result = beginDownloadResult;
                if (result == BeginDownloadResult.NeedSize)
                    return BeginDownloadResult.NoDownload;

                if (result == BeginDownloadResult.Downloaded)
                {
                    Log.ZLogDebug(
                        $"{_item.Name}: HEAD precheck matched local file ({headItem.TotalBytes} bytes), skipping browser GET for {url}"
                    );
                }

                return result;
            }
            catch (OperationCanceledException) when (_item.HasCancelled)
            {
                return BeginDownloadResult.NoDownload;
            }
            catch (Exception ex)
            {
                Log.ZLogDebug(
                    $"{_item.Name}: HEAD precheck fell back to browser for {url}: {ex.Message}"
                );
                return BeginDownloadResult.NoDownload;
            }
        }

        // Fetch WebPage with HttpClient and stream it to disk, bypassing the browser.
        // A non-browser User-Agent avoids Cloudflare browser challenges; the
        // "Windows NT" hint makes SourceForge-style "latest" links resolve to the
        // Windows release instead of the generic default.
        async Task<DownloadOnceResult> DirectDownloadOverHttp()
        {
            try
            {
                _item.Status = DownloadingStatus.WaitingForDownload;

                var startDownloadTimeout =
                    _item.StartDownloadTimeout > 0 ? _item.StartDownloadTimeout : Settings.StartDownloadTimeout;

                HttpResponseMessage? response = null;
                // A wildcard file name (*-x64.exe) is not a gateway URL. Ask the API
                // which asset matches, the same detour a 504 takes below.
                var patternRequest =
                    GitHubReleaseAsset.TryParse(_item.WebPage, out var patternAsset)
                    && patternAsset.IsPattern;
                if (patternRequest)
                {
                    GitHubReleaseAsset.ResolvedAsset? resolvedAsset;
                    try
                    {
                        using var patternCts = CancellationTokenSource.CreateLinkedTokenSource(
                            _item.CancellationToken
                        );
                        patternCts.CancelAfter(TimeSpan.FromSeconds(startDownloadTimeout));
                        resolvedAsset = await TryResolveGitHubReleaseAssetAsync(
                            null,
                            patternCts.Token
                        );
                    }
                    catch (OperationCanceledException) when (_item.HasCancelled)
                    {
                        return DownloadOnceResult.FailedAndNoRetry;
                    }
                    catch (Exception ex)
                    {
                        return Failed(
                            $"Failed to request download URL: {DescribeTransportFailure(ex)}",
                            DownloadOnceResult.FailedAndRetry
                        );
                    }

                    if (resolvedAsset == null)
                        return Failed(
                            $"GitHub release has no single asset matching {patternAsset.FileName}.",
                            _item.HasCancelled
                                ? DownloadOnceResult.FailedAndNoRetry
                                : DownloadOnceResult.FailedAndRetry
                        );

                    if (resolvedAsset.Value.Size > 0 || resolvedAsset.Value.UpdatedAt.HasValue)
                    {
                        var metaItem = new DownloadItem
                        {
                            Url = resolvedAsset.Value.ApiUrl,
                            SuggestedFileName = resolvedAsset.Value.Name,
                            TotalBytes = resolvedAsset.Value.Size,
                            EndTime = resolvedAsset.Value.UpdatedAt,
                            LastUpdateTime = DateTime.Now,
                        };
                        OnBeginDownloadHandler(this, metaItem);
                        switch (beginDownloadResult)
                        {
                            case BeginDownloadResult.Failed:
                                return DownloadOnceResult.FailedAndRetry;
                            case BeginDownloadResult.Downloaded:
                                return await Succeeded(DownloadingStatus.SameFileAlreadyDownloaded);
                            case BeginDownloadResult.HasUpdate:
                                return await Succeeded(DownloadingStatus.HasUpdate);
                        }
                        beginDownloadResult = BeginDownloadResult.NoDownload;
                    }

                    try
                    {
                        using var assetCts = CancellationTokenSource.CreateLinkedTokenSource(
                            _item.CancellationToken
                        );
                        assetCts.CancelAfter(TimeSpan.FromSeconds(startDownloadTimeout));
                        response = await OpenGitHubReleaseAssetStreamAsync(
                            resolvedAsset.Value.ApiUrl,
                            assetCts.Token
                        );
                    }
                    catch (OperationCanceledException) when (_item.HasCancelled)
                    {
                        return DownloadOnceResult.FailedAndNoRetry;
                    }
                    catch (Exception ex)
                    {
                        return Failed(
                            $"Failed to request download URL: {DescribeTransportFailure(ex)}",
                            DownloadOnceResult.FailedAndRetry
                        );
                    }

                    if (response == null)
                        return Failed(
                            $"GitHub release asset download failed for {resolvedAsset.Value.Name}.",
                            _item.HasCancelled
                                ? DownloadOnceResult.FailedAndNoRetry
                                : DownloadOnceResult.FailedAndRetry
                        );
                }
                else
                {
                    // Probe with HEAD first so unchanged files transfer zero body bytes.
                    // Fall back to GET when the server rejects HEAD or omits metadata.
                    var needGet = true;
                    try
                    {
                        using var headCts = CancellationTokenSource.CreateLinkedTokenSource(
                            _item.CancellationToken
                        );
                        headCts.CancelAfter(TimeSpan.FromSeconds(startDownloadTimeout));
                        using var headResp = await SendWithTransportRetryAsync(
                            async (directClient, token) =>
                            {
                                using var req = new HttpRequestMessage(
                                    HttpMethod.Head,
                                    _item.WebPage
                                );
                                req.Headers.AcceptEncoding.ParseAdd("identity");
                                return await directClient.SendAsync(
                                    req,
                                    HttpCompletionOption.ResponseHeadersRead,
                                    token
                                );
                            },
                            headCts.Token
                        );

                        if (headResp.IsSuccessStatusCode)
                        {
                            var headItem = TryBuildDownloadItemFromHeaders(headResp, _item.WebPage);
                            if (
                                headItem != null
                                && (headItem.TotalBytes > 0 || headItem.EndTime.HasValue)
                            )
                            {
                                OnBeginDownloadHandler(this, headItem);
                                switch (beginDownloadResult)
                                {
                                    case BeginDownloadResult.Failed:
                                        return DownloadOnceResult.FailedAndRetry;
                                    case BeginDownloadResult.Downloaded:
                                        return await Succeeded(
                                            DownloadingStatus.SameFileAlreadyDownloaded
                                        );
                                    case BeginDownloadResult.HasUpdate:
                                        return await Succeeded(DownloadingStatus.HasUpdate);
                                }
                                beginDownloadResult = BeginDownloadResult.NoDownload;
                            }
                        }
                        else if (IsGitHubGatewayFailure(headResp.StatusCode))
                        {
                            var failedUri = headResp.RequestMessage?.RequestUri;
                            var resolved = await TryResolveGitHubReleaseAssetAsync(
                                failedUri,
                                headCts.Token
                            );
                            if (resolved != null)
                            {
                                if (resolved.Value.Size > 0 || resolved.Value.UpdatedAt.HasValue)
                                {
                                    var metaItem = new DownloadItem
                                    {
                                        Url = resolved.Value.ApiUrl,
                                        SuggestedFileName = resolved.Value.Name,
                                        TotalBytes = resolved.Value.Size,
                                        EndTime = resolved.Value.UpdatedAt,
                                        LastUpdateTime = DateTime.Now,
                                    };
                                    OnBeginDownloadHandler(this, metaItem);
                                    switch (beginDownloadResult)
                                    {
                                        case BeginDownloadResult.Failed:
                                            return DownloadOnceResult.FailedAndRetry;
                                        case BeginDownloadResult.Downloaded:
                                            return await Succeeded(
                                                DownloadingStatus.SameFileAlreadyDownloaded
                                            );
                                        case BeginDownloadResult.HasUpdate:
                                            return await Succeeded(DownloadingStatus.HasUpdate);
                                    }
                                    beginDownloadResult = BeginDownloadResult.NoDownload;
                                }

                                response = await OpenGitHubReleaseAssetStreamAsync(
                                    resolved.Value.ApiUrl,
                                    headCts.Token
                                );
                                if (response != null)
                                    needGet = false;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (_item.HasCancelled)
                    {
                        return DownloadOnceResult.FailedAndNoRetry;
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogDebug(
                            $"DirectDownload HEAD probe skipped for {_item.Name}: {DescribeTransportFailure(ex)}"
                        );
                    }

                    if (needGet)
                    {
                        try
                        {
                            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(
                                _item.CancellationToken
                            );
                            headerCts.CancelAfter(TimeSpan.FromSeconds(startDownloadTimeout));
                            // A reset mid-handshake throws here, before any byte is saved.
                            // Retry on a new connection; the frequent check will not retry the item.
                            response = await SendWithTransportRetryAsync(
                                (directClient, token) =>
                                    directClient.GetAsync(
                                        _item.WebPage,
                                        HttpCompletionOption.ResponseHeadersRead,
                                        token
                                    ),
                                headerCts.Token
                            );
                        }
                        catch (OperationCanceledException) when (_item.HasCancelled)
                        {
                            return DownloadOnceResult.FailedAndNoRetry;
                        }
                        catch (Exception ex)
                        {
                            return Failed(
                                $"Failed to request download URL: {DescribeTransportFailure(ex)}",
                                DownloadOnceResult.FailedAndRetry
                            );
                        }
                    }
                }

                // github.com/releases/download 504s once a release lists enough assets
                // (Codex publishes ~200). The file is still on the API: that URL 302s
                // to the CDN. Only this gateway failure takes the detour; any other
                // host or status is unchanged. A pattern request already took it.
                if (
                    !patternRequest
                    && response is { IsSuccessStatusCode: false }
                    && IsGitHubGatewayFailure(response.StatusCode)
                )
                {
                    var failedUri = response.RequestMessage?.RequestUri;
                    var statusCode = (int)response.StatusCode;
                    var reason = response.ReasonPhrase;
                    response.Dispose();
                    response = null;

                    if (!_item.HasCancelled)
                    {
                        try
                        {
                            using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(
                                _item.CancellationToken
                            );
                            fallbackCts.CancelAfter(TimeSpan.FromSeconds(startDownloadTimeout));
                            response = await TryGitHubReleaseApiAsync(failedUri, fallbackCts.Token);
                        }
                        catch (OperationCanceledException) when (_item.HasCancelled)
                        {
                            return DownloadOnceResult.FailedAndNoRetry;
                        }
                        catch (Exception ex)
                        {
                            Log.ZLogWarning(
                                $"GitHub API fallback failed for {_item.Name}: {DescribeTransportFailure(ex)}"
                            );
                        }
                    }

                    if (response == null)
                        return Failed(
                            $"Download URL returned {statusCode} {reason}.",
                            _item.HasCancelled
                                ? DownloadOnceResult.FailedAndNoRetry
                                : DownloadOnceResult.FailedAndRetry
                        );
                }

                if (response == null)
                    return Failed(
                        "Failed to request download URL.",
                        DownloadOnceResult.FailedAndRetry
                    );

                using (response)
                {
                    if (!response.IsSuccessStatusCode)
                        return Failed(
                            $"Download URL returned {(int)response.StatusCode} {response.ReasonPhrase}.",
                            DownloadOnceResult.FailedAndRetry
                        );

                    var contentDisposition = response.Content.Headers.ContentDisposition;
                    var fileName =
                        contentDisposition?.FileNameStar ?? contentDisposition?.FileName?.Trim('"');
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        var finalUri = response.RequestMessage?.RequestUri ?? new Uri(_item.WebPage);
                        fileName = Uri.UnescapeDataString(Path.GetFileName(finalUri.LocalPath));
                    }

                    if (string.IsNullOrWhiteSpace(fileName))
                        return Failed(
                            "Cannot determine download file name.",
                            DownloadOnceResult.FailedAndNoRetry
                        );

                    var item = new DownloadItem
                    {
                        Url = response.RequestMessage?.RequestUri?.ToString() ?? _item.WebPage,
                        SuggestedFileName = fileName,
                        TotalBytes = response.Content.Headers.ContentLength ?? 0,
                        EndTime = response.Content.Headers.LastModified?.LocalDateTime,
                        LastUpdateTime = DateTime.Now,
                    };

                    // Reuse the same decision logic as browser downloads
                    // (file type check, same-file detection, testOnly handling).
                    OnBeginDownloadHandler(this, item);

                    switch (beginDownloadResult)
                    {
                        case BeginDownloadResult.Failed:
                            return DownloadOnceResult.FailedAndRetry;
                        case BeginDownloadResult.Downloaded:
                            return await Succeeded(DownloadingStatus.SameFileAlreadyDownloaded);
                        case BeginDownloadResult.HasUpdate:
                            return await Succeeded(DownloadingStatus.HasUpdate);
                    }

                    _item.Status = DownloadingStatus.Downloading;
                    try
                    {
                        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(
                            _item.CancellationToken
                        );
                        downloadCts.CancelAfter(TimeSpan.FromSeconds(Settings.DownloadTimeout));
                        await using var httpStream = await response.Content.ReadAsStreamAsync(
                            downloadCts.Token
                        );
                        await using var fileStream = new FileStream(
                            item.DownloadedFilePath,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.None,
                            81920,
                            useAsync: true
                        );

                        var buffer = new byte[81920];
                        int bytesRead;
                        while (
                            (bytesRead = await httpStream.ReadAsync(buffer, downloadCts.Token)) > 0
                        )
                        {
                            if (_item.HasCancelled)
                            {
                                item.IsCancelled = true;
                                return DownloadOnceResult.FailedAndNoRetry;
                            }

                            await fileStream.WriteAsync(
                                buffer.AsMemory(0, bytesRead),
                                downloadCts.Token
                            );

                            item.ReceivedBytes += bytesRead;
                            item.PercentComplete =
                                item.TotalBytes > 0
                                    ? (int)((double)item.ReceivedBytes / item.TotalBytes * 100)
                                    : 0;

                            var now = DateTime.Now;
                            var elapsed = (now - item.LastUpdateTime).TotalSeconds;
                            if (elapsed >= 0.2)
                            {
                                item.CurrentSpeed = (long)(
                                    (item.ReceivedBytes - item.LastReceivedBytes) / elapsed
                                );
                                item.RemainingTime =
                                    item.CurrentSpeed > 0 && item.TotalBytes > 0
                                        ? TimeSpan.FromSeconds(
                                            (item.TotalBytes - item.ReceivedBytes)
                                                / (double)item.CurrentSpeed
                                        )
                                        : TimeSpan.Zero;
                                item.LastReceivedBytes = item.ReceivedBytes;
                                item.LastUpdateTime = now;
                                OnDownloadProgressHandler(this, item);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (_item.HasCancelled)
                            return DownloadOnceResult.FailedAndNoRetry;
                        return TransferTimedOut();
                    }
                    catch (Exception ex)
                    {
                        return Failed(
                            $"Failed to download file: {ex.Message}",
                            DownloadOnceResult.FailedAndRetry
                        );
                    }

                    if (item.TotalBytes > 0 && item.ReceivedBytes != item.TotalBytes)
                        return Failed(
                            $"Download incomplete: {item.ReceivedBytes} of {item.TotalBytes} bytes.",
                            DownloadOnceResult.FailedAndRetry
                        );

                    if (item.TotalBytes == 0)
                        item.TotalBytes = item.ReceivedBytes;
                    item.PercentComplete = 100;
                    item.IsComplete = true;
                    OnDownloadProgressHandler(this, item);

                    return await Succeeded(DownloadingStatus.Downloaded);
                }
            }
            finally
            {
                DisposeDirectClient();
            }
        }

        async Task<DownloadOnceResult> ClickAndTriggerDownload()
        {
            var frameNames = string.IsNullOrWhiteSpace(_item.Frames)
                ? []
                : _item.Frames.Split('`').Select(x => x.Trim()).ToList();

            var xpathOrScripts = _item.GetXPathOrScripts();
            for (var i = 0; i < xpathOrScripts.Count; i++)
            {
                var stepWatch = Stopwatch.StartNew();

                _item.Status = DownloadingStatus.WaitingForLoadEnd;
                var outcome = "timed out";
                for (var seconds = 0; seconds < Settings.LoadPageEndTimeout; seconds++)
                {
                    if (_item.HasCancelled)
                        return DownloadOnceResult.FailedAndNoRetry;
                    if (await Browser.WaitForMainFrameLoadEnd(TimeSpan.FromSeconds(1)))
                    {
                        outcome = "ended";
                        break;
                    }

                    // A click that swaps the page in place - GitHub's turbo does this -
                    // raises no load event, so the wait above can only time out. The URL
                    // changing under us says the new page is in; the network going quiet
                    // since then says it has finished arriving.
                    if (Browser.HasNavigatedInPlace && Browser.IsPageSettled)
                    {
                        outcome = "settled in place";
                        break;
                    }
                }

                // Which of the three it was decides how to read every number after it.
                Log.ZLogDebug(
                    $"{_item.Name} step {i + 1}: load wait {outcome} after {stepWatch.Elapsed.TotalSeconds:F1}s"
                );

                // A floor for the pages known to need one, no longer a toll every item pays:
                // what the page still owes us is waited for below, by watching for it.
                if (_item.WaitSecondsBeforeClick > 0)
                    await Task.Delay(_item.WaitSecondsBeforeClick * 1000);

                var xpathOrScript = xpathOrScripts[i];
                var frameName = i < frameNames.Count ? frameNames[i] : string.Empty;

                // Whatever is left of the page budget, and never less than the click budget.
                // The wait above now ends at DOMContentLoaded, so the slack it used to burn
                // is spent here instead - waiting for the page's own scripts, which is what
                // "the page is not ready yet" actually means.
                var readyBudget = TimeSpan.FromSeconds(
                    Math.Max(
                        Math.Max(1, Settings.TryClickCount * Settings.TryClickInterval),
                        Settings.LoadPageEndTimeout - stepWatch.Elapsed.TotalSeconds
                    )
                );

                // Is XPath
                if (
                    xpathOrScript.StartsWith("//")
                        && xpathOrScript.Length >= 3
                        && char.IsLetter(xpathOrScript[2])
                    || xpathOrScript.StartsWith("(//")
                        && xpathOrScript.Length >= 4
                        && char.IsLetter(xpathOrScript[3])
                )
                {
                    _item.Status = DownloadingStatus.Clicking;

                    var targetState = await WaitForClickTarget(
                        xpathOrScript,
                        frameName,
                        readyBudget
                    );
                    if (_item.HasCancelled)
                        return DownloadOnceResult.FailedAndNoRetry;
                    // Anything other than a link clicked on a page that never settled is a
                    // click that may well land on nothing - worth saying so up front when
                    // the download then fails to start.
                    if (targetState != ClickTargetState.ReadyLink && !Browser.IsPageSettled)
                        Log.ZLogInformation(
                            $"{_item.Name}: clicking a {targetState} target on an unsettled page after {stepWatch.Elapsed.TotalSeconds:F1}s: {xpathOrScript}"
                        );

                    // Arm the load and download waits before the click - the click is what
                    // navigates or starts the download.
                    precheckArmed = i == xpathOrScripts.Count - 1;
                    Browser.PrepareLoadEvents();

                    // Scroll to the element first
                    var scrollScript = $$"""
                        {
                            let element = document.evaluate("{{xpathOrScript}}", document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
                            let elementRect = element.getBoundingClientRect();
                            let absoluteElementTop = elementRect.top + window.pageYOffset;
                            let middle = absoluteElementTop - (window.innerHeight / 2);
                            window.scrollTo(0, middle);
                        }
                        """;
                    if (!await Browser.TryEvaluateJavascript(scrollScript, frameName))
                    {
                        // If scroll failed, try to click directly.
                        Log.ZLogError(
                            $"Failed to scroll to, error: {Browser.LastJavascriptError}"
                        );
                    }

                    // Then click - exactly once. The target was waited for rather than
                    // hammered, and a second click on a page that did accept the first one
                    // would start a second download.
                    if (!await Browser.Click(xpathOrScript, frameName))
                        return Failed(
                            $"Failed to click, error: {Browser.LastJavascriptError}",
                            DownloadOnceResult.FailedAndRetry
                        );
                }
                else // Is JavaScript
                {
                    _item.Status = DownloadingStatus.ExecutingScript;

                    // The script drives the page, so the page's own scripts have to be there
                    // first: DOMContentLoaded is too early to tell, settling says they are.
                    await WaitForPageSettled(readyBudget);
                    if (_item.HasCancelled)
                        return DownloadOnceResult.FailedAndNoRetry;

                    precheckArmed = i == xpathOrScripts.Count - 1;
                    Browser.PrepareLoadEvents();

                    // Scripts often include their own wait/retry loops (and may return a
                    // Promise that WebView2 awaits). Do not re-run the whole script many
                    // times — each attempt can take a long time.
                    if (!await Browser.TryEvaluateJavascript(xpathOrScript, frameName, count: 1))
                        return Failed(
                            $"Failed to execute script: {Browser.LastJavascriptError}",
                            DownloadOnceResult.FailedAndRetry
                        );
                }
            }

            return DownloadOnceResult.Succeeded;
        }

        // The browser started a transfer before it knew the length. Content-Length
        // from that response, or a HEAD of the same URL, decides whether the local
        // file is already that file. True means it is, and the staged bytes have
        // been dropped.
        async Task<bool> ResolveUnknownSizeAsCurrent(string url, string localPath)
        {
            var size = ResolveDownloadSize(downloadFileSize, await ResolveContentLength(url));
            if (size <= 0 || !File.Exists(localPath))
                return false;

            var info = new FileInfo(localPath);
            var isSame = IsSameDownload(size, downloadFileTime, info.Length, info.LastWriteTime);
            var isOlder =
                !isSame
                && IsOlderThanStored(size, downloadFileTime, info.Length, info.LastWriteTime);
            if (!isSame && !isOlder)
            {
                downloadFileSize = size;
                return false;
            }

            downloadFileSize = size;
            // The bytes did not change. Stamping a drifted Last-Modified onto the
            // file would be a write for a file we just decided not to touch.
            downloadFileTime = null;
            targetFilePath = localPath;
            if (isOlder)
                Log.ZLogInformation(
                    $"{_item.Name}: remote file is older than local ({info.LastWriteTime:yyyy-MM-dd HH:mm:ss}); skipping stale mirror"
                );
            else
                Log.ZLogInformation(
                    $"{_item.Name}: Content-Length {size} matches the local file; not downloading"
                );
            await AbandonStagedDownload();
            return true;
        }

        async Task AbandonStagedDownload()
        {
            Browser.Cancel();
            var staged = downloadedFilePath;
            downloadedFilePath = string.Empty;
            if (!string.IsNullOrEmpty(staged))
                await DeleteStagedFile(staged);
        }

        async Task<long> ResolveContentLength(string url)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(500);
            do
            {
                if (Browser.TryGetResponseContentLength(url, out var seen))
                    return seen;

                // The browser asked for gzip. That Content-Length is not the
                // file, so waiting longer will not produce one.
                if (Browser.ResponseWasEncoded(url))
                    break;

                if (DateTime.UtcNow >= deadline)
                    break;

                await Task.Delay(50);
            } while (!_item.HasCancelled);

            if (_item.HasCancelled)
                return 0;

            return await TryHeadContentLength(url, _item.EffectiveProxy);
        }

        // Called when download starts, decide whether to download.
        void OnBeginDownloadHandler(object? o, DownloadItem item)
        {
            // Pinning the name is the recipe's business, so overwrite the server's
            // suggestion here at the source: the paths below, the progress line and
            // the download metadata then all speak of the file that actually lands.
            if (!string.IsNullOrWhiteSpace(_item.SaveAsFileName))
                item.SuggestedFileName = _item.SaveAsFileName.Trim();

            suggestedFileName = item.SuggestedFileName;
            downloadFileSize = item.TotalBytes;
            downloadFileTime = item.EndTime;

            // Download to the system download folder first, then move to the
            // download directory once it is complete. The destination is not
            // assumed to be an ordinary local folder: it may be a network share,
            // or a folder something else is watching and syncing. Writing a
            // growing file there would have it synced over and over, and an
            // interrupted one would be propagated to every device. Nothing shows
            // up in the destination until it is a finished file.
            downloadedFilePath = Path.Combine(SoftwareItem.SystemDownloadFolder, suggestedFileName);
            var ext = Path.GetExtension(item.SuggestedFileName).ToLower();

            // A Unix CLI ships as a bare binary: Claude Code is "claude", the Grok CLI
            // is "grok-<version>-macos-aarch64" - and the dots in that version make
            // GetExtension hand back ".34-macos-aarch64", so an empty extension is not
            // the only shape to allow. What this check is really guarding against is a
            // page served instead of a file, and that always arrives as .html or .htm,
            // so anything that is not shaped like a real extension is safe to accept.
            var isBareUnixBinary = !LooksLikeFileExtension(ext);

            if (
                !isBareUnixBinary
                && !ExecutableFileTypes.Contains(ext)
                && !MacInstallerFileTypes.Contains(ext)
                && !ArchiveFileTypes.Contains(ext)
            )
            {
                Failed(
                    $"Unexpected file name: {suggestedFileName}",
                    DownloadOnceResult.FailedAndNoRetry
                );
                beginDownloadResult = BeginDownloadResult.Failed;
                item.IsCancelled = true;
                return;
            }

            targetFilePath = Path.Join(_primaryDirectory, suggestedFileName);

            // Archive metadata is the durable server-side identity. Once it exists,
            // do not let a retained or hand-modified archive override that identity.
            if (
                TryCompareArchiveMetadata(
                    _item,
                    targetFilePath,
                    downloadFileSize,
                    downloadFileTime,
                    out var metadataFilePath,
                    out var metadataMatches
                )
            )
            {
                if (metadataMatches)
                {
                    beginDownloadResult = BeginDownloadResult.Downloaded;
                    targetFilePath = metadataFilePath;
                    item.IsCancelled = true;
                    return;
                }

                // A metadata mismatch means the server has an update. Comparing the
                // retained archive as a second opinion would violate that contract.
                if (testOnly)
                {
                    beginDownloadResult = BeginDownloadResult.HasUpdate;
                    item.IsCancelled = true;
                    return;
                }

                beginDownloadResult = BeginDownloadResult.Started;
                item.DownloadedFilePath = downloadedFilePath;
                return;
            }

            // Compare file size to determine download or not.
            // Epic Launcher download page may change its file name for each download.
            // Find the old file and check the size.
            var oldFile = targetFilePath;
            if (
                !File.Exists(oldFile)
                && !string.IsNullOrWhiteSpace(_item.FilePatternToDeleteBeforeDownload)
            )
            {
                oldFile = Directory
                    .GetFiles(_primaryDirectory, _item.FilePatternToDeleteBeforeDownload)
                    .FirstOrDefault();
            }

            if (File.Exists(oldFile))
            {
                var fileInfo = new FileInfo(oldFile);

                // Prefer size comparison when the server reports the file size.
                // When the size is unknown (no Content-Length, e.g. chunked transfer),
                // fall back to comparing the server's Last-Modified time against the local
                // file's modification time. Downloaded files are stamped with that time in
                // Succeeded(), so a match means the file is unchanged. Without either signal
                // we cannot tell, so treat it as needing download.
                var isSameFile = IsSameDownload(
                    downloadFileSize,
                    downloadFileTime,
                    fileInfo.Length,
                    fileInfo.LastWriteTime
                );
                var isOlderFile =
                    !isSameFile
                    && IsOlderThanStored(
                        downloadFileSize,
                        downloadFileTime,
                        fileInfo.Length,
                        fileInfo.LastWriteTime
                    );

                if (isSameFile || isOlderFile)
                {
                    if (isOlderFile)
                        Log.ZLogInformation(
                            $"{_item.Name}: remote file ({downloadFileTime:yyyy-MM-dd HH:mm:ss}, {downloadFileSize} bytes) is older than local ({fileInfo.LastWriteTime:yyyy-MM-dd HH:mm:ss}, {fileInfo.Length} bytes); skipping stale mirror"
                        );
                    beginDownloadResult = BeginDownloadResult.Downloaded;
                    targetFilePath = oldFile;
                    // The bytes did not change. Stamping a drifted Last-Modified
                    // onto the file would be a write for a file we just decided
                    // not to touch.
                    downloadFileTime = null;
                    item.IsCancelled = true;
                    return;
                }

                // WebView2 raises DownloadStarting before TotalBytesToReceive is
                // filled in, even when the response has Content-Length. A
                // Last-Modified that has moved since this file was stamped is
                // not, on its own, a reason to transfer it again.
                if (downloadFileSize <= 0 && !_item.DirectDownload)
                {
                    beginDownloadResult = BeginDownloadResult.NeedSize;
                    pendingLocalPath = oldFile;
                    pendingDownloadUrl = item.Url;
                    item.DownloadedFilePath = downloadedFilePath;
                    Log.ZLogDebug(
                        $"{_item.Name}: download started with no reported size; resolving Content-Length before deciding"
                    );
                    return;
                }
            }

            if (testOnly)
            {
                beginDownloadResult = BeginDownloadResult.HasUpdate;
                item.IsCancelled = true;
                return;
            }

            beginDownloadResult = BeginDownloadResult.Started;
            // Tell the browser to download to the downloadingFilePath.
            item.DownloadedFilePath = downloadedFilePath;
        }

        // Called when download progress changes.
        void OnDownloadProgressHandler(object? o, DownloadItem item)
        {
            // Download file name may change if same file exists.
            downloadedFilePath = item.DownloadedFilePath;

            _item.Progress =
                $"{item.SuggestedFileName}"
                + $" - {item.PercentComplete:00}%"
                + $" - {item.ReceivedBytes:#,###} / {item.TotalBytes:#,###} Bytes"
                + $" - {item.CurrentSpeed / 1024:#,###} KB/s"
                + $" - {item.RemainingTime:hh\\:mm\\:ss}";
        }

        // When download is completed, move file to target directory.
        // finalStatus can be: Downloaded, SameFileAlreadyDownloaded, HasUpdate
        async Task<DownloadOnceResult> Succeeded(DownloadingStatus finalStatus)
        {
            _item.Status = finalStatus;

            _item.Progress = $"{suggestedFileName} - {(double)downloadFileSize:#,###} Bytes";

            if (testOnly) // finalStatus == HasUpdate
                return DownloadOnceResult.Succeeded;

            try
            {
                var primaryWasCopied = false;
                // A new version starts unprocessed; the same version keeps whatever
                // an earlier run recorded.
                bool? processedThisVersion =
                    finalStatus == DownloadingStatus.Downloaded ? false : null;

                // Delete other old files in the same directory.
                await DeleteOtherFilesInSameDirectory(targetFilePath);

                // Copy file from downloading folder to target directory.
                if (File.Exists(downloadedFilePath))
                {
                    if (downloadFileTime.HasValue)
                        File.SetLastWriteTime(downloadedFilePath, downloadFileTime.Value);

                    primaryWasCopied = await CopyFileIfChanged(
                        downloadedFilePath,
                        targetFilePath,
                        true
                    );
                }

                // Extract target file and copy to download directory 2.
                if (File.Exists(targetFilePath))
                {
                    if (downloadFileTime.HasValue)
                        File.SetLastWriteTime(targetFilePath, downloadFileTime.Value);

                    // The file now in the download directory is the version this
                    // machine has, whether it arrived just now or was already
                    // there. Recorded here, before extraction may consume it, and
                    // only for the primary directory - a copy in
                    // DownloadDirectory2 is the same version, not a later one.
                    RecordDownloadedFileTime(targetFilePath, downloadFileTime);

                    await FinalizeArchiveFile(
                        _item,
                        targetFilePath,
                        processedThisVersion,
                        deleteArchive: false,
                        downloadFileSize,
                        downloadFileTime
                    );

                    string? targetFile2 = null;
                    var secondaryWasCopied = false;
                    if (!string.IsNullOrEmpty(_secondaryDirectory))
                    {
                        targetFile2 = Path.Combine(
                            _secondaryDirectory,
                            Path.GetFileName(targetFilePath)
                        );
                        await DeleteOtherFilesInSameDirectory(targetFile2);
                        secondaryWasCopied = await CopyFileIfChanged(targetFilePath, targetFile2);

                        if (await DownloadDirectoryAccess.FileExistsAsync(targetFile2))
                            await FinalizeArchiveFile(
                                _item,
                                targetFile2,
                                processedThisVersion,
                                deleteArchive: false,
                                downloadFileSize,
                                downloadFileTime
                            );
                    }

                    await ProcessFile(_primaryDirectory, targetFilePath, primaryWasCopied);

                    if (
                        targetFile2 is not null
                        && await DownloadDirectoryAccess.FileExistsAsync(targetFile2)
                    )
                        await ProcessFile(_secondaryDirectory, targetFile2, secondaryWasCopied);
                }
            }
            catch (PostProcessException ex)
            {
                // Status already names the step that failed. The file is on disk,
                // so downloading it again would not help.
                return Failed(ex.Message, DownloadOnceResult.FailedAndNoRetry);
            }
            catch (Exception ex)
            {
                // Only change status when copying file fails.
                _item.Status = DownloadingStatus.CopyingFile;
                return Failed(ex.Message, DownloadOnceResult.FailedAndNoRetry);
            }

            // Extraction and event scripts name their step in Status while they run;
            // once they are done the item ends in the status it succeeded with.
            if (!_item.CancellationToken.IsCancellationRequested)
                _item.Status = finalStatus;

            return DownloadOnceResult.Succeeded;

            // Runs extraction and event scripts on the file in one download directory.
            async Task ProcessFile(string directory, string filePath, bool wasCopied)
            {
                // A retained same-version archive whose processing never completed
                // is retried without a second download.
                var retryRetainedArchive =
                    finalStatus == DownloadingStatus.SameFileAlreadyDownloaded
                    && IsArchiveFile(filePath)
                    && !(
                        DownloadMetadataStore.TryGet(directory, _item.Name, out var metadata)
                        && metadata.Processed
                    );

                var scriptRan = false;
                var extracted = false;

                if (wasCopied || retryRetainedArchive)
                    scriptRan |= await CallEventScript(directory, "AfterDownload", filePath);

                if (finalStatus == DownloadingStatus.Downloaded || retryRetainedArchive)
                {
                    extracted = await ExtractArchiveFile(filePath);
                    scriptRan |= await CallEventScript(directory, "AfterExtract", filePath);
                }

                // Extraction is what the recipe asks for when it wants the contents
                // rather than the archive, so an extracted archive is spent. Scripts
                // alone leave it in place: they may upload or install the archive
                // itself. Deleting only after AfterExtract keeps it available there.
                if (extracted || scriptRan)
                    await FinalizeArchiveFile(
                        _item,
                        filePath,
                        processed: true,
                        deleteArchive: extracted,
                        downloadFileSize,
                        downloadFileTime
                    );
            }
        }

        Task DeleteOtherFilesInSameDirectory(string filePath)
        {
            if (testOnly || string.IsNullOrWhiteSpace(_item.FilePatternToDeleteBeforeDownload))
                return Task.CompletedTask;

            var dir = Path.GetDirectoryName(filePath)!;

            return DeleteOldVersions(dir, _item.FilePatternToDeleteBeforeDownload, filePath);
        }

        DownloadOnceResult TransferTimedOut()
        {
            _item.DownloadTimedOut = true;
            Log.ZLogWarning($"{_item.Name}: download timed out after {Settings.DownloadTimeout}s; skipping retries and handing off after the batch");
            return Failed(
                $"Download timed out after {Settings.DownloadTimeout} seconds.",
                DownloadOnceResult.FailedAndNoRetry
            );
        }

        // When download fails, return error message.
        DownloadOnceResult Failed(string errorMessage, DownloadOnceResult downloadOnceResult)
        {
            _item.ErrorMessage = $"When {_item.Status}: {errorMessage}";
            _item.Status = DownloadingStatus.Failed;
            _item.Progress = string.Empty;

            return downloadOnceResult;
        }

        async Task<bool> CallEventScript(string directory, string eventName, string filePath)
        {
            var script = Path.Join(directory, eventName + ".cmd");
            var isBatch = File.Exists(script);
            if (!isBatch)
            {
                script = Path.Join(directory, eventName + ".ps1");
                if (!File.Exists(script))
                    return false;
            }

            _item.Status = DownloadingStatus.RunningEventScript;

            var (fileName, arguments) = isBatch
                // A batch file is not an executable, so it goes through cmd.exe.
                // cmd strips the outermost pair of quotes from /c, hence the extra
                // pair around the whole command line for paths with spaces.
                ? ("cmd.exe", $"/c \"\"{script}\" \"{filePath}\"\"")
                : (
                    "powershell",
                    $"-ExecutionPolicy Bypass -NoProfile -File \"{script}\" \"{filePath}\""
                );

            // The file path is the first argument, and has been since the first
            // event script. These say the same thing without taking an argument
            // position - a script written against the old contract keeps working,
            // and one that wants to act only on what just arrived (upload it, say)
            // can tell which item and which event it is being run for.
            var environment = new Dictionary<string, string>
            {
                ["SOFTWARECRAWLER_EVENT"] = eventName,
                ["SOFTWARECRAWLER_ITEM"] = _item.Name,
                ["SOFTWARECRAWLER_FILE"] = filePath,
                ["SOFTWARECRAWLER_DIRECTORY"] = directory,
            };

            var exitCode = await RunProcessAsync(
                fileName,
                arguments,
                directory,
                $"{eventName} script {script}",
                EventScriptTimeout,
                _item.CancellationToken,
                environment
            );

            // The user put the script there to finish the job; a failure that only
            // showed up as a vanished console window used to pass as success.
            if (exitCode != 0)
                throw new PostProcessException(
                    exitCode == -1
                        ? $"{eventName} script could not start, timed out or was cancelled: {script}"
                        : $"{eventName} script exited with code {exitCode}: {script}"
                );

            return true;
        }
    }

    /// <summary>
    /// Notes how old the file left in the download directory is. The server's
    /// Last-Modified is preferred over the file's own timestamp: the two agree
    /// once the file has been stamped with it, and when the server gave no date
    /// the local write time is the best there is.
    /// </summary>
    private void RecordDownloadedFileTime(string targetFilePath, DateTime? downloadFileTime)
    {
        try
        {
            var fileTime = downloadFileTime ?? File.GetLastWriteTime(targetFilePath);
            _item.LastDownloadedFileTime = fileTime;
            DownloadHistoryStore.Update(_item.Name, lastDownloadedFileTime: fileTime);
        }
        catch (Exception ex)
        {
            // The history is a convenience; a download must not fail over it.
            Log.ZLogWarning(
                $"Could not record the downloaded file time for {_item.Name}: {ex.Message}"
            );
        }
    }

    internal static async Task FinalizeArchiveFile(
        SoftwareItem item,
        string archivePath,
        bool? processed,
        bool deleteArchive,
        long knownSize = 0,
        DateTime? lastModified = null
    )
    {
        if (!IsArchiveFile(archivePath) || !File.Exists(archivePath))
            return;

        var directory = Path.GetDirectoryName(archivePath)!;
        var fileName = Path.GetFileName(archivePath);
        var info = new FileInfo(archivePath);
        DownloadMetadataStore.Write(
            directory,
            new DownloadMetadataStore.Entry
            {
                ItemName = item.Name,
                Source = item.WebPage,
                FileName = fileName,
                Size = knownSize > 0 ? knownSize : info.Length,
                LastModified = lastModified,
                // null keeps what an earlier run recorded for this same file.
                Processed =
                    processed
                    ?? (
                        DownloadMetadataStore.TryGet(directory, item.Name, out var existing)
                        && existing.Processed
                        && string.Equals(existing.FileName, fileName, StringComparison.Ordinal)
                    ),
            }
        );

        if (deleteArchive)
            await Task.Run(() => File.Delete(archivePath));
    }

    /// <summary>
    /// Whether <paramref name="ext"/> (as <see cref="Path.GetExtension(string)"/> returns
    /// it, leading dot included) is shaped like a real file extension rather than the
    /// tail of a dotted name.
    /// </summary>
    private static bool LooksLikeFileExtension(string ext) =>
        ext.Length is >= 2 and <= 9 && ext[0] == '.' && ext.Skip(1).All(char.IsLetterOrDigit);

    internal static bool IsArchiveFile(string path) =>
        ArchiveFileTypes.Contains(Path.GetExtension(path).ToLowerInvariant());

    internal static bool TryCompareArchiveMetadata(
        SoftwareItem item,
        string targetFilePath,
        long currentSize,
        DateTime? currentLastModified,
        out string metadataFilePath,
        out bool isSame
    )
    {
        metadataFilePath = string.Empty;
        isSame = false;

        // The metadata belongs to the directory the file is going to, which is
        // not always the item's own: an unreachable directory hands the job to
        // the second one, metadata included.
        var directory = Path.GetDirectoryName(targetFilePath) ?? string.Empty;

        if (
            !IsArchiveFile(targetFilePath)
            || !DownloadMetadataStore.TryGet(directory, item.Name, out var metadata)
            || string.IsNullOrWhiteSpace(metadata.FileName)
            || !IsArchiveFile(metadata.FileName)
            || !string.Equals(
                Path.GetFileName(metadata.FileName),
                metadata.FileName,
                StringComparison.Ordinal
            )
        )
            return false;

        metadataFilePath = Path.Join(directory, metadata.FileName);
        isSame =
            IsSameDownload(currentSize, currentLastModified, metadata.Size, metadata.LastModified)
            || IsOlderThanStored(
                currentSize,
                currentLastModified,
                metadata.Size,
                metadata.LastModified
            );
        return true;
    }

    /// <summary>How often the page is asked whether it is ready to be acted on.</summary>
    private const int ReadyPollIntervalMs = 200;

    /// <summary>
    /// Waits for a click target to become clickable, and reports the state it is in when
    /// the wait ends. A plain link is clicked the moment it appears. Anything else only
    /// works if the page's scripts have run, so it waits for the page to settle - but no
    /// longer: once settled, nothing more is coming, and a missing target is waited for to
    /// the last moment because the click can only fail without it.
    /// </summary>
    private async Task<ClickTargetState> WaitForClickTarget(
        string xpath,
        string frameName,
        TimeSpan budget
    )
    {
        var watch = Stopwatch.StartNew();
        var state = ClickTargetState.Missing;

        while (!_item.HasCancelled)
        {
            state = await Browser.ProbeClickTarget(xpath, frameName);
            if (state == ClickTargetState.ReadyLink)
                break;
            if (state != ClickTargetState.Missing && Browser.IsPageSettled)
                break;
            if (watch.Elapsed >= budget)
                break;

            await Task.Delay(ReadyPollIntervalMs);
        }

        return state;
    }

    /// <summary>Waits until the page stops fetching, or the budget runs out.</summary>
    private async Task WaitForPageSettled(TimeSpan budget)
    {
        var watch = Stopwatch.StartNew();
        while (!_item.HasCancelled && !Browser.IsPageSettled && watch.Elapsed < budget)
            await Task.Delay(ReadyPollIntervalMs);
    }

    private static readonly List<string> ExecutableFileTypes = [".exe", ".msi", ".vsix", ".msix"];

    /// <summary>
    /// macOS installer images. Nothing here ever runs or unpacks them: they are
    /// downloaded so a Mac can pick them up from the share, so they only have to
    /// pass the accepted-download check.
    /// </summary>
    private static readonly List<string> MacInstallerFileTypes = [".dmg", ".pkg"];

    private static readonly List<string> ArchiveFileTypes = [".zip", ".rar", ".7z", ".gz", ".tgz"];

    /// <summary>
    /// Archives that are a tar wrapped in a compressor: 7-Zip peels one layer per
    /// run, so unpacking them takes a second pass over the tar that falls out.
    /// </summary>
    private static readonly List<string> CompressedTarFileTypes = [".gz", ".tgz"];

    /// <summary>
    /// The size to compare. The browser's own figure wins when it has one.
    /// Zero means it spoke too early; the Content-Length observed on the same
    /// response (or a HEAD of the download URL) is what the server sent.
    /// </summary>
    internal static long ResolveDownloadSize(long browserReportedSize, long observedContentLength) =>
        browserReportedSize > 0 ? browserReportedSize : observedContentLength;

    /// <summary>
    /// Content-Length of <paramref name="url"/>, or 0 when the server does not
    /// say, answers with a page, or cannot be asked. An HTML body is rejected
    /// so an error page cannot impersonate an installer of the same length.
    /// </summary>
    private static async Task<long> TryHeadContentLength(string url, string? proxy)
    {
        if (string.IsNullOrWhiteSpace(url))
            return 0;

        try
        {
            using var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
            };
            if (!string.IsNullOrWhiteSpace(proxy))
                handler.Proxy = new WebProxy(proxy);

            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "SoftwareCrawler/1.0 (Windows NT 10.0; Win64; x64)"
            );

            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            // The browser's download is gzipped and its Content-Length is the
            // compressed size. Ask for the bytes that will actually be stored.
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead
            );
            if (!response.IsSuccessStatusCode)
                return 0;

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (
                mediaType is not null
                && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
            )
                return 0;

            var length = response.Content.Headers.ContentLength ?? 0;
            if (length > 0)
                Log.ZLogDebug($"HEAD {url} Content-Length {length}");
            return length;
        }
        catch (Exception ex)
        {
            Log.ZLogDebug($"HEAD {url} did not report a size: {ex.Message}");
            return 0;
        }
    }

    private static readonly HashSet<string> NonDownloadExtensions = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ".html",
        ".htm",
        ".xhtml",
        ".php",
        ".asp",
        ".aspx",
        ".jsp",
        ".cfm",
        ".js",
        ".mjs",
        ".css",
        ".json",
        ".xml",
        ".svg",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".webp",
        ".ico",
    };

    /// <summary>
    /// Decides whether a WebView2 navigation triggered by the final recipe step
    /// looks like a direct file download candidate worth probing with HTTP HEAD
    /// before letting the browser start a full GET transfer.
    /// </summary>
    internal static bool ShouldPrecheckNavigationUrl(
        string url,
        string itemWebPage,
        string saveAsFileName,
        bool isArmed,
        ISet<string> allowedUrls
    )
    {
        if (!isArmed || string.IsNullOrWhiteSpace(url) || allowedUrls.Contains(url))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (
            !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        )
            return false;

        if (
            !string.IsNullOrWhiteSpace(itemWebPage)
            && string.Equals(url, itemWebPage, StringComparison.OrdinalIgnoreCase)
        )
            return false;

        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path) || path.EndsWith('/'))
            return false;

        var fileName = Uri.UnescapeDataString(Path.GetFileName(path));
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (
            ExecutableFileTypes.Contains(ext)
            || MacInstallerFileTypes.Contains(ext)
            || ArchiveFileTypes.Contains(ext)
        )
            return true;

        if (
            !string.IsNullOrWhiteSpace(saveAsFileName)
            && !NonDownloadExtensions.Contains(ext)
        )
            return true;

        return false;
    }

    internal static DownloadItem? TryBuildDownloadItemFromHeaders(
        HttpResponseMessage response,
        string fallbackUrl
    )
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (
            mediaType is not null
            && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
        )
            return null;

        var contentDisposition = response.Content.Headers.ContentDisposition;
        var fileName =
            contentDisposition?.FileNameStar ?? contentDisposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(fileName))
        {
            var finalUri = response.RequestMessage?.RequestUri ?? new Uri(fallbackUrl);
            fileName = Uri.UnescapeDataString(Path.GetFileName(finalUri.LocalPath));
        }

        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        return new DownloadItem
        {
            Url = response.RequestMessage?.RequestUri?.ToString() ?? fallbackUrl,
            SuggestedFileName = fileName,
            TotalBytes = response.Content.Headers.ContentLength ?? 0,
            EndTime = response.Content.Headers.LastModified?.LocalDateTime,
            LastUpdateTime = DateTime.Now,
        };
    }

    private static async Task<DownloadItem?> TryHeadDownloadItemAsync(
        string url,
        string? proxy,
        string? referer,
        CancellationToken cancellationToken
    )
    {
        using var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
        };
        if (!string.IsNullOrWhiteSpace(proxy))
            handler.Proxy = new WebProxy(proxy);

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "SoftwareCrawler/1.0 (Windows NT 10.0; Win64; x64)"
        );

        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (
            !string.IsNullOrWhiteSpace(referer)
            && Uri.TryCreate(referer, UriKind.Absolute, out var refUri)
            && (
                refUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || refUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            )
        )
            request.Headers.Referrer = refUri;

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        if (!response.IsSuccessStatusCode)
            return null;

        var item = TryBuildDownloadItemFromHeaders(response, url);
        if (item == null || (item.TotalBytes <= 0 && !item.EndTime.HasValue))
            return null;

        return item;
    }

    internal static bool IsOlderThanStored(
        long currentSize,
        DateTime? currentLastModified,
        long storedSize,
        DateTime? storedLastModified
    )
    {
        if (currentSize > 0 && storedSize == currentSize)
            return false;

        return currentLastModified.HasValue
            && storedLastModified.HasValue
            && currentLastModified.Value < storedLastModified.Value.AddSeconds(-2);
    }

    internal static bool IsSameDownload(
        long currentSize,
        DateTime? currentLastModified,
        long storedSize,
        DateTime? storedLastModified
    )
    {
        if (currentSize > 0)
            return storedSize == currentSize;

        return currentLastModified.HasValue
            && storedLastModified.HasValue
            && Math.Abs(
                    (currentLastModified.Value - storedLastModified.Value).TotalSeconds
                ) < 2;
    }

    /// <summary>
    /// A step that runs after the file is in place - extraction, an event script -
    /// failed. The download itself is done, so the pipeline reports this without
    /// retrying, and <see cref="DownloadingStatus"/> already names the step.
    /// </summary>
    private sealed class PostProcessException(string message) : Exception(message);

    /// <summary>
    /// How long an event script may run. A script that waits on something that
    /// never happens - a tray app ignoring a polite close - would otherwise hold
    /// the whole batch until somebody notices.
    /// </summary>
    internal static readonly TimeSpan EventScriptTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Extraction is bounded too, with room for big archives on slow shares.</summary>
    internal static readonly TimeSpan SevenZipTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Runs a helper process to completion with no console window and returns its
    /// exit code, or -1 when it could not be started, timed out or was cancelled -
    /// in the last two cases after killing its whole process tree. Output is
    /// captured and logged on failure: these run unattended at night, where a
    /// window that flashes an error and closes tells nobody anything.
    /// </summary>
    internal static async Task<int> RunProcessAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        string what,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (environment is not null)
            foreach (var (key, value) in environment)
                startInfo.Environment[key] = value;

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                Log.ZLogWarning($"{what} could not be started.");
                return -1;
            }

            // Start draining both pipes before waiting: a helper that fills a pipe
            // buffer blocks until somebody reads it, and we would never get there.
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                // A batch file's children (timeout, tasklist) would keep the pipes
                // open and outlive cmd.exe, so the whole tree has to go.
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning($"{what} could not be killed: {ex.Message}");
                }

                Log.ZLogWarning(
                    $"{what} {(cancellationToken.IsCancellationRequested ? "was cancelled" : $"did not finish within {timeout}")} and was killed."
                );
                return -1;
            }

            if (process.ExitCode != 0)
            {
                var output = string.Join(
                        Environment.NewLine,
                        new[] { await standardOutput, await standardError }.Where(text =>
                            !string.IsNullOrWhiteSpace(text)
                        )
                    )
                    .Trim();
                Log.ZLogWarning($"{what} exited with code {process.ExitCode}: {output}");
            }

            return process.ExitCode;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"{what} could not be run: {ex.Message}");
            return -1;
        }
    }

    /// <summary>
    /// Marks a download still in flight. It sits in the destination directory, so
    /// it has to be recognisable there: never offered as the finished file, never
    /// swept up by a delete pattern.
    /// </summary>
    /// <summary>
    /// More matches than one item's download history could plausibly be. Past this
    /// the pattern is not describing old versions any more - it is describing
    /// somebody else's folder.
    /// </summary>
    private const int MaxOldVersionsToDelete = 10;

    /// <summary>
    /// Picks the files <paramref name="pattern"/> claims are this item's earlier
    /// downloads, keeping <paramref name="keepFile"/>. The pattern is the whole
    /// contract: it is written to name this item's files and nothing else, which
    /// is what lets several items share a folder. The only thing checked here is
    /// that it has not obviously stopped describing one item's history, which is
    /// the shape of a pattern aimed at a general downloads folder.
    ///
    /// Returns what it deleted, for the log and for the tests.
    /// </summary>
    internal static IReadOnlyList<string> SelectOldVersions(
        string directory,
        string pattern,
        string keepFile
    )
    {
        if (string.IsNullOrWhiteSpace(pattern) || !Directory.Exists(directory))
            return [];

        var doomed = Directory
            .GetFiles(directory, pattern)
            .Where(file => !string.Equals(file, keepFile, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (doomed.Count > MaxOldVersionsToDelete)
        {
            Log.ZLogWarning(
                $"Keeping the {doomed.Count} files matching '{pattern}' in {directory}: "
                    + $"more than one item's old versions should be"
            );
            return [];
        }

        return doomed;
    }

    /// <inheritdoc cref="SelectOldVersions"/>
    internal static Task<IReadOnlyList<string>> DeleteOldVersions(
        string directory,
        string pattern,
        string keepFile
    )
    {
        // Run on a background thread to avoid blocking the UI while scanning /
        // deleting files.
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            try
            {
                var doomed = SelectOldVersions(directory, pattern, keepFile);

                foreach (var file in doomed)
                    File.Delete(file);

                if (doomed.Count > 0)
                    Log.ZLogInformation(
                        $"Deleted {doomed.Count} old file(s) in {directory}: "
                            + $"{string.Join(", ", doomed.Select(Path.GetFileName))}"
                    );

                return doomed;
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Failed to delete other files in {directory}");
                return [];
            }
        });
    }

    private const int DeleteStagedFileAttempts = 10;

    private const int DeleteStagedFileIntervalMs = 500;

    /// <summary>
    /// Removes the file left in the staging folder, tolerating the brief lock
    /// WebView2's download scan holds after a transfer ends. Gives up after a few
    /// seconds rather than retrying forever: a leftover staged file is untidy, but
    /// a delete that never returns stalls every remaining item in the run.
    /// Returns whether the file is gone.
    /// </summary>
    internal static async Task<bool> DeleteStagedFile(string path)
    {
        for (var attempt = 1; attempt <= DeleteStagedFileAttempts; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return true;

                File.Delete(path);
                return true;
            }
            catch when (attempt < DeleteStagedFileAttempts)
            {
                await Task.Delay(DeleteStagedFileIntervalMs);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(
                    $"Gave up deleting the staged file {path} after {DeleteStagedFileAttempts} attempts: {ex.Message}"
                );
            }
        }

        return false;
    }

    internal static Task<bool> CopyFileIfChanged(
        string sourceFile,
        string targetFile,
        bool move = false
    )
    {
        // Run synchronous file I/O on a background thread so the UI thread
        // is not blocked while moving / copying potentially large files.
        return Task.Run(() =>
        {
            var sourceFileInfo = new FileInfo(sourceFile);
            var targetFileInfo = new FileInfo(targetFile);

            // Same number of bytes is the same file. A timestamp that drifted
            // on a share is not a new version, and rewriting a multi-gigabyte
            // installer fails the item when something else has it open. Zero
            // length has no size to trust, so the timestamp still decides,
            // matching IsSameDownload.
            if (targetFileInfo.Exists)
            {
                if (sourceFileInfo.Length > 0)
                {
                    if (sourceFileInfo.Length == targetFileInfo.Length)
                        return false;
                }
                else if (
                    sourceFileInfo.Length == targetFileInfo.Length
                    && sourceFileInfo.LastWriteTime == targetFileInfo.LastWriteTime
                )
                {
                    return false;
                }
            }

            // Copy / move sourceFile to targetFile.
            if (move)
            {
                try
                {
                    File.Move(sourceFile, targetFile, true);
                }
                catch
                {
                    // WebView2 download safe check may lock the file. Try to copy.
                    File.Copy(sourceFile, targetFile, true);
                }
            }
            else
            {
                File.Copy(sourceFile, targetFile, true);
            }

            File.SetLastWriteTime(targetFile, sourceFileInfo.LastWriteTime);

            return true;
        });
    }

    private static readonly string SevenZipPath = Path.Combine(
        AppDomain.CurrentDomain.SetupInformation.ApplicationBase!,
        "7-Zip",
        "7z.exe"
    );

    /// <summary>
    /// Runs only the extraction step, so it can be exercised end to end without
    /// downloading anything first.
    /// </summary>
    internal static Task ExtractOnly(SoftwareItem item, string archiveFile) =>
        new DownloadPipeline(item, testOnly: false).ExtractArchiveFile(archiveFile);

    private async Task<bool> ExtractArchiveFile(string archiveFile)
    {
        if (!_item.ExtractAfterDownload)
            return false;

        if (!IsArchiveFile(archiveFile))
            return false;

        var archiveDir = Path.GetDirectoryName(archiveFile)!;
        // Older or hand-edited recipes can deserialize an empty optional column
        // as null. Treat it as no filter before passing it to Directory.GetFiles.
        var pattern = _item.FilePatternToDeleteBeforeExtraction ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(pattern))
            await Task.Run(() =>
                Directory.GetFiles(archiveDir, pattern).ToList().ForEach(File.Delete)
            );

        _item.Status = DownloadingStatus.Extracting;

        await RunSevenZip(archiveFile, archiveDir);

        // A .tar.gz only gives up its tar on the first pass. Unpack that tar too and
        // delete it, so the download directory does not end up holding an archive the
        // recipe never asked to keep.
        if (CompressedTarFileTypes.Contains(Path.GetExtension(archiveFile).ToLowerInvariant()))
        {
            var tarFile =
                FindUnwrappedTarFile(archiveDir, archiveFile)
                ?? throw new PostProcessException(
                    $"No tar file appeared after unpacking {archiveFile}"
                );

            await RunSevenZip(tarFile, archiveDir);
            await Task.Run(() => File.Delete(tarFile));
        }

        if (_item.ExtractToRoot)
        {
            // Flattening leaves the archive's empty directory entries behind.
            await Task.Run(() =>
            {
                foreach (var subDirectory in Directory.GetDirectories(archiveDir))
                    if (
                        Directory.GetFiles(subDirectory).Length == 0
                        && Directory.GetDirectories(subDirectory).Length == 0
                    )
                        Directory.Delete(subDirectory);
            });
        }

        return true;
    }

    private async Task RunSevenZip(string archiveFile, string archiveDir)
    {
        var extractCommand = _item.ExtractToRoot ? "e" : "x";
        var exitCode = await RunProcessAsync(
            SevenZipPath,
            $@"{extractCommand} -y -o""{archiveDir}"" ""{archiveFile}"" -r",
            archiveDir,
            $"7-Zip extracting {Path.GetFileName(archiveFile)}",
            SevenZipTimeout,
            _item.CancellationToken
        );

        // 7-Zip reports 1 for non-fatal warnings, such as a file it could not read;
        // 2 and up are real failures, and -1 means it never started.
        if (exitCode < 0 || exitCode >= 2)
            throw new PostProcessException($"7-Zip exited with code {exitCode}: {archiveFile}");
    }

    /// <summary>
    /// Locates the tar 7-Zip just wrote next to its compressed original. The name comes
    /// from the compressed member, which is <c>foo.tar</c> for both <c>foo.tar.gz</c> and
    /// <c>foo.tgz</c> - but the .tgz spelling can also arrive as a bare <c>foo</c>.
    /// </summary>
    private static string? FindUnwrappedTarFile(string archiveDir, string archiveFile)
    {
        var stem = Path.Combine(archiveDir, Path.GetFileNameWithoutExtension(archiveFile));

        foreach (var candidate in new[] { stem, stem + ".tar" })
            if (File.Exists(candidate))
                return candidate;

        return null;
    }

    /// <summary>
    /// The <see cref="HttpClient"/> whose response is still being read. A failed
    /// attempt replaces it so the next one does not reuse that connection.
    /// </summary>
    private HttpClient? _directClient;

    /// <summary>
    /// How many times to open the download URL when the peer drops the connection.
    /// A frequent check does not retry the item, and the drop usually clears on
    /// the next connection. The caller's timeout still bounds all of the attempts.
    /// </summary>
    private const int DownloadUrlTransportAttempts = 3;

    /// <summary>
    /// Handler for one direct-download attempt. TLS resumption stays off: a
    /// reset handshake leaves a session ticket in this process, and the next
    /// connection presents it and is reset again. These requests are header
    /// checks, so a full handshake is cheap next to a stuck item.
    /// </summary>
    internal static SocketsHttpHandler CreateDirectDownloadHandler(string? proxy)
    {
        var handler = new SocketsHttpHandler();
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxy);
        }
        else
        {
            // Empty means go direct. Leaving UseProxy at its default would
            // still pick up the process default proxy.
            handler.UseProxy = false;
        }

        handler.SslOptions.AllowTlsResume = false;
        return handler;
    }

    /// <summary>
    /// A browser navigation that ended before any download could start. A
    /// connection the peer reset, or one that never completed. ConnectionAborted
    /// is not one of these: that is how a navigation turns into a download, and
    /// how Chromium reports its own retry of a reset.
    /// </summary>
    internal static bool IsBrowserTransportFailure(string? webErrorStatus)
    {
        return webErrorStatus
            is "ConnectionReset"
                or "CannotConnect"
                or "Disconnected"
                or "ServerUnreachable"
                or "Timeout"
                or "HostNameNotResolved";
    }

    /// <summary>
    /// The proxy a transport attempt should use. The first attempt honors the
    /// item. A direct item whose handshake is reset retries through the machine
    /// proxy when one is configured: the same direct path keeps getting reset,
    /// and that proxy is the one the item can already opt into.
    /// </summary>
    internal static string? ProxyForTransportAttempt(
        int attempt,
        string? itemProxy,
        string? machineProxy
    )
    {
        if (!string.IsNullOrWhiteSpace(itemProxy))
            return itemProxy;

        if (attempt > 1 && !string.IsNullOrWhiteSpace(machineProxy))
            return machineProxy;

        return null;
    }

    /// <summary>
    /// Drops the previous direct-download client and opens one that will not
    /// resume a TLS session.
    /// </summary>
    private HttpClient ReplaceDirectClient(string? proxy)
    {
        _directClient?.Dispose();
        _directClient = new HttpClient(CreateDirectDownloadHandler(proxy))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _directClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "SoftwareCrawler/1.0 (Windows NT 10.0; Win64; x64)"
        );
        return _directClient;
    }

    private void DisposeDirectClient()
    {
        _directClient?.Dispose();
        _directClient = null;
    }

    /// <summary>
    /// Sends again when the failure is a dropped connection rather than an HTTP
    /// status. Each attempt gets a new client: a request message cannot be sent
    /// twice, and a failed connection must not be reused.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithTransportRetryAsync(
        Func<HttpClient, CancellationToken, Task<HttpResponseMessage>> send,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            var proxy = ProxyForTransportAttempt(attempt, _item.EffectiveProxy, Settings.Proxy);
            var client = ReplaceDirectClient(proxy);
            try
            {
                return await send(client, cancellationToken);
            }
            catch (Exception ex)
                when (
                    attempt < DownloadUrlTransportAttempts
                    && !cancellationToken.IsCancellationRequested
                    && IsTransientTransportFailure(ex)
                )
            {
                var nextProxy = ProxyForTransportAttempt(
                    attempt + 1,
                    _item.EffectiveProxy,
                    Settings.Proxy
                );
                var via =
                    string.IsNullOrWhiteSpace(_item.EffectiveProxy)
                    && !string.IsNullOrWhiteSpace(nextProxy)
                        ? " through the proxy"
                        : "";
                Log.ZLogWarning(
                    $"Download {_item.Name}: attempt {attempt} to request the download URL failed ({DescribeTransportFailure(ex)}), retrying{via}"
                );
            }
        }
    }

    /// <summary>
    /// A connection the peer closed before the response headers arrived. A
    /// handshake reset is <see cref="HttpRequestError.SecureConnectionError"/>
    /// ("The SSL connection could not be established"). An EOF while the request
    /// is in flight is a raw <see cref="IOException"/> ("unexpected EOF or 0
    /// bytes from the transport stream"), which <c>HttpConnection</c> wraps as
    /// <see cref="HttpRequestError.Unknown"/>. Status codes are not exceptions,
    /// so they never match here.
    /// </summary>
    internal static bool IsTransientTransportFailure(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
                return false;

            if (current is not HttpRequestException http)
                continue;

            if (
                http.HttpRequestError
                    is HttpRequestError.SecureConnectionError
                        or HttpRequestError.ConnectionError
                        or HttpRequestError.ResponseEnded
            )
                return true;

            // MapSendException copies an HttpIOException's error onto the outer
            // exception, so those are classified above. A raw IOException is left
            // as Unknown: that is the unexpected-EOF drop.
            if (
                http.HttpRequestError == HttpRequestError.Unknown
                && ContainsIoException(http.InnerException)
            )
                return true;
        }

        return false;
    }

    private static bool ContainsIoException(Exception? exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            // A cancel that happens to wrap an IOException is the caller's token,
            // not a dropped connection. The outer loop applies the same rule.
            if (current is OperationCanceledException)
                return false;

            if (current is IOException)
                return true;
        }

        return false;
    }

    /// <summary>
    /// The failure the log should keep. The outer text only says to see the inner
    /// exception, and that inner text is the reset itself.
    /// </summary>
    internal static string DescribeTransportFailure(Exception exception)
    {
        var innermost = exception;
        while (innermost.InnerException != null)
            innermost = innermost.InnerException;

        if (ReferenceEquals(innermost, exception) || string.IsNullOrWhiteSpace(innermost.Message))
            return exception.Message;

        var outer = exception.Message;
        const string trailer = ", see inner exception.";
        if (outer.EndsWith(trailer, StringComparison.Ordinal))
            outer = string.Concat(outer.AsSpan(0, outer.Length - trailer.Length), ":");

        return $"{outer} {innermost.Message}";
    }

    private static bool IsGitHubGatewayFailure(HttpStatusCode status) =>
        status is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// Asks the GitHub API for the asset the release-download gateway refused.
    /// Returns the CDN response, still open at the headers, or null when this
    /// URL is not a release asset or the API cannot name the file.
    /// </summary>
    private async Task<GitHubReleaseAsset.ResolvedAsset?> TryResolveGitHubReleaseAssetAsync(
        Uri? failedUri,
        CancellationToken cancellationToken
    )
    {
        if (
            (failedUri == null || !GitHubReleaseAsset.TryParse(failedUri, out var asset))
            && !GitHubReleaseAsset.TryParse(_item.WebPage, out asset)
        )
            return null;

        if (asset.IsPattern)
            Log.ZLogInformation(
                $"Download {_item.Name}: resolving asset matching {asset.FileName} through the GitHub API"
            );
        else
            Log.ZLogInformation(
                $"Download {_item.Name}: GitHub release gateway failed, resolving {asset.FileName} through the API"
            );

        string json;
        using (
            var releaseResponse = await SendWithTransportRetryAsync(
                async (directClient, token) =>
                {
                    using var releaseRequest = new HttpRequestMessage(
                        HttpMethod.Get,
                        GitHubReleaseAsset.ReleaseApiUrl(asset)
                    );
                    releaseRequest.Headers.Accept.ParseAdd("application/vnd.github+json");
                    return await directClient.SendAsync(
                        releaseRequest,
                        HttpCompletionOption.ResponseHeadersRead,
                        token
                    );
                },
                cancellationToken
            )
        )
        {
            if (!releaseResponse.IsSuccessStatusCode)
            {
                Log.ZLogWarning(
                    $"GitHub API fallback for {_item.Name} got {(int)releaseResponse.StatusCode} {releaseResponse.ReasonPhrase}"
                );
                return null;
            }

            json = await releaseResponse.Content.ReadAsStringAsync(cancellationToken);
        }

        var resolved = GitHubReleaseAsset.FindAsset(json, asset.FileName);
        if (resolved == null)
        {
            Log.ZLogWarning(
                $"GitHub API fallback for {_item.Name} found no asset named {asset.FileName}"
            );
            return null;
        }

        return resolved;
    }

    private async Task<HttpResponseMessage?> OpenGitHubReleaseAssetStreamAsync(
        string assetUrl,
        CancellationToken cancellationToken
    )
    {
        // Without application/octet-stream, the asset URL returns JSON metadata
        // instead of redirecting at the file. A new request each attempt: one
        // HttpRequestMessage cannot be sent twice.
        var fileResponse = await SendWithTransportRetryAsync(
            async (directClient, token) =>
            {
                using var fileRequest = new HttpRequestMessage(HttpMethod.Get, assetUrl);
                fileRequest.Headers.Accept.ParseAdd("application/octet-stream");
                return await directClient.SendAsync(
                    fileRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    token
                );
            },
            cancellationToken
        );
        if (!fileResponse.IsSuccessStatusCode)
        {
            Log.ZLogWarning(
                $"GitHub API asset for {_item.Name} returned {(int)fileResponse.StatusCode} {fileResponse.ReasonPhrase}"
            );
            fileResponse.Dispose();
            return null;
        }

        return fileResponse;
    }

    private async Task<HttpResponseMessage?> TryGitHubReleaseApiAsync(
        Uri? failedUri,
        CancellationToken cancellationToken
    )
    {
        var resolved = await TryResolveGitHubReleaseAssetAsync(failedUri, cancellationToken);
        if (resolved == null)
            return null;

        return await OpenGitHubReleaseAssetStreamAsync(resolved.Value.ApiUrl, cancellationToken);
    }
}
