using System.CommandLine;
using System.Text;
using Avalonia;
using Avalonia.Media;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Services;
using ZLogger;

namespace SoftwareCrawler;

static class Program
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(Program));

    [STAThread]
    public static void Main(string[] args)
    {
        if (
            SelfUpdateApplier.TryHandleApplyUpdate(
                args,
                out var updateExitCode,
                isPayloadFile: AutoUpdateService.IsUpdatePayloadFile,
                targetExeName: AutoUpdateService.AppExeName
            )
        )
        {
            Environment.ExitCode = updateExitCode;
            return;
        }

        var downloadAllOption = new Option<bool>("--download-all")
        {
            Description = "Download all software",
        };
        var autoCloseOption = new Option<bool>("--auto-close")
        {
            Description = "Auto close after download",
        };
        var forceCloseOption = new Option<bool>("--force-close")
        {
            Description = "Force close after download",
        };
        var trayOption = new Option<bool>("--tray")
        {
            Description = "Start hidden in the notification area",
        };
        var rootCommand = new RootCommand("Software Crawler")
        {
            downloadAllOption,
            autoCloseOption,
            forceCloseOption,
            trayOption,
        };
        var parseResult = rootCommand.Parse(args);
        if (parseResult.Errors.Count > 0)
        {
            Console.WriteLine(parseResult.Errors[0].Message);
            return;
        }

        var downloadAll = parseResult.GetValue(downloadAllOption);
        var autoClose = parseResult.GetValue(autoCloseOption);
        var forceClose = parseResult.GetValue(forceCloseOption);
        var tray = parseResult.GetValue(trayOption);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        LogManager.MinimumLevel = DebugInstanceContext.IsDebugBuild
            ? LogLevel.Debug
            : LogLevel.Information;
        LogManager.EnableLogging();
        Log.ZLogInformation(
            $"Program starts (build {AutoUpdateService.GetDisplayVersion()}, instance {DebugInstanceContext.InstanceLabel})"
        );

        // A second instance from the same folder would fight this one over the WebView2
        // profile and break every download that needs the proxy.
        using var instanceGuard = SingleInstanceGuard.Acquire();
        if (!instanceGuard.IsOnlyInstance)
        {
            Log.ZLogWarning(
                $"Another instance already runs from {AppContext.BaseDirectory} (pid {instanceGuard.OwnerProcessId}); this one exits so the two do not share the WebView2 profile"
            );
            if (!downloadAll)
                instanceGuard.TryActivateOwnerWindow();
            LogManager.Shutdown();
            return;
        }

        // Older builds kept this machine's data in the roaming folder. Move it
        // before anything reads it, or an upgrade would start from empty.
        MachineDataMigration.Run();
        if (SettingsStore.HasPendingMigration)
            SettingsStore.SaveIfChanged();
        AutoUpdateService.CleanUp();

        // Pick up settings and list edits made outside the app. Both config
        // folders are watched: the shared list lives in one, this machine's
        // settings in the other.
        ConfigChangeMonitor.Watch(
            SettingsStore.ResolveConfigRoot(),
            SettingsService.MachineConfigRoot,
            SoftwareManager.WatchedTemplateFolder
        );

        // Only Debug builds actually listen; the call is a no-op otherwise.
        DebugMcpServer.Start();

        App.LaunchOptions = new AppLaunchOptions(downloadAll, autoClose, forceClose, tray);

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            AutoFixService.Shutdown();
            DebugMcpServer.Stop();
            ConfigChangeMonitor.Stop();
            Log.ZLogInformation($"Program ends");
            LogManager.Shutdown();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
            .UseWin32()
            .UseSkia()
            .UseHarfBuzz()
            .With(
                new Win32PlatformOptions
                {
                    RenderingMode = [Win32RenderingMode.Software],
                    CompositionMode = [Win32CompositionMode.RedirectionSurface],
                }
            )
            .With(
                new FontManagerOptions
                {
                    DefaultFamilyName = "Microsoft YaHei UI",
                    FontFallbacks =
                    [
                        new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI") },
                        new FontFallback { FontFamily = new FontFamily("Microsoft YaHei") },
                        new FontFallback { FontFamily = new FontFamily("Segoe UI") },
                    ],
                }
            )
            .LogToTrace();
}
