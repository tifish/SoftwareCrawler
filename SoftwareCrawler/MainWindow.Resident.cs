using System.Diagnostics;
using System.Runtime;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using JeekTools;
using SoftwareCrawler.Services;
using ZLogger;

namespace SoftwareCrawler;

/// <summary>
/// The resident half of the window: Avalonia <see cref="TrayIcon"/>, close-to-tray behaviour,
/// off-screen <see cref="BrowserHostWindow"/> parking, and the <see cref="DownloadScheduler"/>.
/// </summary>
public partial class MainWindow
{
    internal static MainWindow? Current { get; private set; }

    private TrayIcon? _trayIcon;
    private DownloadScheduler? _scheduler;
    private BrowserHostWindow? _browserHostWindow;
    private bool _residentMode;
    private bool _startHidden;
    private bool _allowClose;
    private bool _browserWanted;
    private CancellationTokenSource? _memoryTrimCts;

    internal void ScheduleMemoryTrim()
    {
        _memoryTrimCts?.Cancel();
        _memoryTrimCts?.Dispose();
        var cts = new CancellationTokenSource();
        _memoryTrimCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), cts.Token);
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer trim request.
            }
        });
    }

    private PixelPoint OffScreenLocation
    {
        get
        {
            var maxRight = 1920;
            var maxBottom = 1080;
            foreach (var screen in Screens.All)
            {
                if (screen.Bounds.Right > maxRight)
                    maxRight = screen.Bounds.Right;
                if (screen.Bounds.Bottom > maxBottom)
                    maxBottom = screen.Bounds.Bottom;
            }
            return new PixelPoint(maxRight + 200, maxBottom + 200);
        }
    }

    private static PixelPoint OnScreenLocation => new(100, 100);

    internal void ApplyBrowserHostPlacement()
    {
        if (_browserHostWindow is { IsClosed: false } host)
        {
            var onScreen = _browserWanted && (!_residentMode || IsVisible);
            host.Position = onScreen ? OnScreenLocation : OffScreenLocation;
            host.UpdateControllerBounds();
        }

        UpdateShowBrowserButton();
    }

    private void UpdateShowBrowserButton()
    {
        ShowBrowserButton.Content = IsBrowserWindowShown ? "Hide browser" : "Show browser";
    }

    internal bool IsBrowserWindowShown =>
        _browserHostWindow is { IsClosed: false } host && host.Position != OffScreenLocation;

    internal void ShowBrowserWindow()
    {
        if (_browserHostWindow is null || _browserHostWindow.IsClosed)
            return;

        _browserWanted = true;
        ApplyBrowserHostPlacement();

        if (_browserHostWindow.WindowState == WindowState.Minimized)
            _browserHostWindow.WindowState = WindowState.Normal;

        if (!_browserHostWindow.IsVisible)
            _browserHostWindow.Show();
        _browserHostWindow.Activate();
    }

    internal void HideBrowserWindow()
    {
        _browserWanted = false;
        ApplyBrowserHostPlacement();
    }

    internal void ToggleBrowserWindow()
    {
        if (IsBrowserWindowShown)
            HideBrowserWindow();
        else
            ShowBrowserWindow();
    }

    public DownloadScheduler? Scheduler => _scheduler;

    internal void ConfigureResidentMode(bool resident, bool startHidden)
    {
        _residentMode = resident;
        _startHidden = resident && startHidden;
        _browserWanted = !_startHidden;
    }

    private void SetUpTrayIcon()
    {
        if (!_residentMode || Application.Current is not { } app)
            return;

        var showItem = new NativeMenuItem("Show");
        showItem.Click += (_, _) => ShowMainWindow();

        var runFrequentItem = new NativeMenuItem("Check frequent items now");
        runFrequentItem.Click += (_, _) => RunScheduleNow(ScheduledRunKind.Frequent);

        var runFullItem = new NativeMenuItem("Download all now");
        runFullItem.Click += (_, _) => RunScheduleNow(ScheduledRunKind.Full);

        var exitItem = new NativeMenuItem("Exit");
        exitItem.Click += (_, _) => ExitApplication();

        var menu = new NativeMenu();
        menu.Items.Add(showItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(runFrequentItem);
        menu.Items.Add(runFullItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = App.AppIcon,
            ToolTipText = DebugInstanceContext.DecorateTitle("Software Crawler"),
            Menu = menu,
            IsVisible = true,
        };
        _trayIcon.Clicked += (_, _) => ShowMainWindow();

        TrayIcon.SetIcons(app, [_trayIcon]);
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is null)
            return;

        _trayIcon.IsVisible = false;
        if (Application.Current is { } app)
            TrayIcon.SetIcons(app, []);
        _trayIcon.Dispose();
        _trayIcon = null;
    }

    private void StartScheduler()
    {
        if (!_residentMode)
            return;

        _scheduler = new DownloadScheduler(
            RunScheduledAsync,
            () => DownloadBatch.IsRunning || SoftwareItem.IsDownloading
        );
        _scheduler.Start();
    }

    private bool HandleCloseToTray(WindowClosingEventArgs e)
    {
        if (
            !_residentMode
            || _allowClose
            || e.CloseReason != WindowCloseReason.WindowClosing
        )
            return false;

        e.Cancel = true;
        HideToTray();
        return true;
    }

    internal void ShowMainWindow()
    {
        FlushPendingGridRebind();

        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
        ApplyBackgroundPriority();
        ApplyBrowserHostPlacement();
    }

    internal void HideToTray()
    {
        Hide();
        ApplyBackgroundPriority();
        ApplyBrowserHostPlacement();
        ScheduleMemoryTrim();
    }

    internal void ToggleMainWindow()
    {
        if (IsVisible)
            HideToTray();
        else
            ShowMainWindow();
    }

    internal void ExitApplication()
    {
        _allowClose = true;
        Close();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void ApplyBackgroundPriority()
    {
        if (!_residentMode)
            return;

        try
        {
            var desired = IsVisible
                ? ProcessPriorityClass.Normal
                : ProcessPriorityClass.BelowNormal;
            using var current = Process.GetCurrentProcess();
            if (current.PriorityClass != desired)
                current.PriorityClass = desired;
        }
        catch (Exception ex)
        {
            Log.ZLogDebug(ex, $"Could not change process priority");
        }
    }

    private async Task RunScheduledAsync(ScheduledRunKind kind, IReadOnlyList<SoftwareItem> items)
    {
        var retryCount = Settings.DownloadRetryCount;
        await RunBatchAsync(items, testOnly: false, retryCount, operation: $"Scheduled{kind}");
        _ = AutoFixService.OnRoundFinishedAsync(kind, items, DownloadBatch.HasCancelled);
    }

    private void RunScheduleNow(ScheduledRunKind kind)
    {
        if (_scheduler is null)
            return;

        _ = _scheduler.RunNowAsync(kind);
    }
}
