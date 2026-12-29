using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Microsoft.Web.WebView2.Core;

namespace SoftwareCrawler;

/// <summary>
/// The Avalonia window hosting the native WebView2 <see cref="CoreWebView2Controller"/>.
///
/// It never takes focus when shown (<see cref="Window.ShowActivated"/> is false), stays out of
/// the taskbar, and intercepts user close to raise <see cref="HideRequested"/> so the main window
/// parks it off-screen rather than tearing WebView2 down.
/// </summary>
public sealed class BrowserHostWindow : Window
{
    private CoreWebView2Controller? _controller;

    public BrowserHostWindow()
    {
        Title = "SoftwareCrawler Browser";
        Icon = App.AppIcon;
        Width = 1280;
        Height = 800;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        Opened += (_, _) => UpdateControllerBounds();
        ScalingChanged += (_, _) => UpdateControllerBounds();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ClientSizeProperty || e.Property == BoundsProperty)
                UpdateControllerBounds();
        };
        Closing += OnWindowClosing;
        Closed += (_, _) => IsClosed = true;
    }

    public bool AllowClose { get; set; }

    public bool IsClosed { get; private set; }

    /// <summary>Raised when the user closes the window, meaning "get it out of my sight".</summary>
    public event EventHandler? HideRequested;

    /// <summary>Ensures the window has a native HWND (shown off-screen without stealing focus).</summary>
    public IntPtr EnsureShownForWebView2()
    {
        if (!IsVisible)
            Show();
        return TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
    }

    public void AttachController(CoreWebView2Controller controller)
    {
        _controller = controller;
        _controller.IsVisible = true;
        UpdateControllerBounds();
    }

    public void DetachController()
    {
        _controller = null;
    }

    public void UpdateControllerBounds()
    {
        if (_controller is null)
            return;

        try
        {
            var scale = RenderScaling > 0 ? RenderScaling : 1.0;
            var width = Math.Max(1, (int)Math.Round(ClientSize.Width * scale));
            var height = Math.Max(1, (int)Math.Round(ClientSize.Height * scale));
            _controller.Bounds = new Rectangle(0, 0, width, height);
        }
        catch
        {
            // Controller may be closing during proxy switch or exit.
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!AllowClose && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            HideRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
