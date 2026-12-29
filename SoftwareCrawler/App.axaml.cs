using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using JeekTools;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Models;
using SoftwareCrawler.Services;
using ZLogger;

namespace SoftwareCrawler;

public sealed record AppLaunchOptions(
    bool DownloadAll,
    bool AutoClose,
    bool ForceClose,
    bool Tray
);

public partial class App : Application
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(App));

    private static WindowIcon? _appIcon;

    internal static AppLaunchOptions LaunchOptions { get; set; } = new(false, false, false, false);

    public static WindowIcon AppIcon =>
        _appIcon ??= new WindowIcon(
            AssetLoader.Open(new Uri("avares://SoftwareCrawler/Assets/SoftwareCrawler.ico"))
        );

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ApplyTheme(Settings.ColorMode);
    }

    public static void ApplyTheme(AppColorMode mode)
    {
        if (Current is not { } app)
            return;

        app.RequestedThemeVariant = mode switch
        {
            AppColorMode.Dark => ThemeVariant.Dark,
            AppColorMode.Classic => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var opts = LaunchOptions;
            var resident = !opts.DownloadAll;
            var startHidden = resident && opts.Tray;

            desktop.ShutdownMode = resident
                ? ShutdownMode.OnExplicitShutdown
                : ShutdownMode.OnMainWindowClose;

            var mainWindow = new MainWindow();
            mainWindow.ConfigureResidentMode(resident: resident, startHidden: startHidden);
            desktop.MainWindow = mainWindow;

            if (startHidden)
            {
                Log.ZLogInformation(
                    $"Started in the notification area; the main window stays hidden"
                );
            }
            else
            {
                mainWindow.Show();
            }

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await mainWindow.EnsureInitializedAsync();

                    if (opts.DownloadAll)
                    {
                        var success = await mainWindow.DownloadAll();
                        if (opts.ForceClose || (success && opts.AutoClose))
                            mainWindow.ExitApplication();
                    }
                }
                catch (Exception ex)
                {
                    Log.ZLogError(ex, $"An error occurred during startup initialization");
                    await MessageDialog.ShowErrorAsync(mainWindow, "Software Crawler", ex.Message);
                }
            });
        }

        base.OnFrameworkInitializationCompleted();
    }
}
