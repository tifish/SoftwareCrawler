using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace SoftwareCrawler;

public enum MessageDialogResult
{
    Ok,
    Yes,
    No,
    Cancel,
}

/// <summary>
/// Lightweight theme-aware Avalonia modal message dialog replacing WinForms MessageBox.
/// </summary>
public static class MessageDialog
{
    public static Task ShowInfoAsync(Window? owner, string title, string message) =>
        ShowAsync(owner, title, message, [new("OK", MessageDialogResult.Ok, IsDefault: true)]);

    public static Task ShowWarningAsync(Window? owner, string title, string message) =>
        ShowAsync(owner, title, message, [new("OK", MessageDialogResult.Ok, IsDefault: true)]);

    public static Task ShowErrorAsync(Window? owner, string title, string message) =>
        ShowAsync(owner, title, message, [new("OK", MessageDialogResult.Ok, IsDefault: true)]);

    public static async Task<bool> ShowYesNoAsync(
        Window? owner,
        string title,
        string message,
        bool defaultNo = false
    )
    {
        var result = await ShowAsync(
            owner,
            title,
            message,
            [
                new("Yes", MessageDialogResult.Yes, IsDefault: !defaultNo),
                new("No", MessageDialogResult.No, IsDefault: defaultNo, IsCancel: true),
            ]
        );
        return result == MessageDialogResult.Yes;
    }

    public static Task<MessageDialogResult> ShowOkCancelAsync(
        Window? owner,
        string title,
        string message
    ) =>
        ShowAsync(
            owner,
            title,
            message,
            [
                new("OK", MessageDialogResult.Ok, IsDefault: true),
                new("Cancel", MessageDialogResult.Cancel, IsCancel: true),
            ]
        );

    public static Task<MessageDialogResult> ShowYesNoCancelAsync(
        Window? owner,
        string title,
        string message
    ) =>
        ShowAsync(
            owner,
            title,
            message,
            [
                new("Yes", MessageDialogResult.Yes, IsDefault: true),
                new("No", MessageDialogResult.No),
                new("Cancel", MessageDialogResult.Cancel, IsCancel: true),
            ]
        );

    private sealed record DialogButtonSpec(
        string Label,
        MessageDialogResult Result,
        bool IsDefault = false,
        bool IsCancel = false
    );

    private static async Task<MessageDialogResult> ShowAsync(
        Window? owner,
        string title,
        string message,
        IReadOnlyList<DialogButtonSpec> buttons
    )
    {
        var chosen = buttons.Last().Result;
        var window = new Window
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Software Crawler" : title,
            Icon = App.AppIcon,
            Width = 460,
            MinWidth = 340,
            MaxWidth = 640,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = owner is null,
            WindowStartupLocation =
                owner is { IsVisible: true }
                    ? WindowStartupLocation.CenterOwner
                    : WindowStartupLocation.CenterScreen,
        };

        var root = new StackPanel
        {
            Margin = new Thickness(18, 16, 18, 16),
            Spacing = 16,
        };

        var messageScroll = new ScrollViewer
        {
            MaxHeight = 360,
            Content = new SelectableTextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
            },
        };
        root.Children.Add(messageScroll);

        var buttonBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        foreach (var spec in buttons)
        {
            var button = new Button
            {
                Content = spec.Label,
                MinWidth = 78,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                IsDefault = spec.IsDefault,
                IsCancel = spec.IsCancel,
            };
            button.Click += (_, _) =>
            {
                chosen = spec.Result;
                window.Close();
            };
            buttonBar.Children.Add(button);
        }
        root.Children.Add(buttonBar);

        window.Content = root;

        if (owner is { IsVisible: true })
            await window.ShowDialog(owner);
        else
        {
            var tcs = new TaskCompletionSource();
            window.Closed += (_, _) => tcs.TrySetResult();
            window.Show();
            await tcs.Task;
        }

        return chosen;
    }
}
