using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SoftwareCrawler;

public partial class SearchWindow : Window
{
    public string SearchText => SearchTextBox.Text ?? "";
    public bool MatchCase => MatchCaseCheckBox.IsChecked == true;
    public bool FirstMatchPerRow => FirstMatchPerRowCheckBox.IsChecked == true;

    public event EventHandler? SearchNext;
    public event EventHandler? SearchPrevious;
    public event EventHandler? SearchTextChanged;

    public SearchWindow()
    {
        InitializeComponent();
        Icon = App.AppIcon;
        Opened += (_, _) => FocusSearchInput();
    }

    public void FocusSearchInput()
    {
        SearchTextBox.Focus();
        SearchTextBox.SelectAll();
    }

    public void SetResultStatus(string text) => StatusTextBlock.Text = text;

    private void SearchTextBox_TextChanged(object? sender, TextChangedEventArgs e) =>
        SearchTextChanged?.Invoke(this, EventArgs.Empty);

    private void OptionCheckBox_Changed(object? sender, RoutedEventArgs e) =>
        SearchTextChanged?.Invoke(this, EventArgs.Empty);

    private void SearchTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                SearchPrevious?.Invoke(this, EventArgs.Empty);
            else
                SearchNext?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            SearchPrevious?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            SearchNext?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void NextButton_Click(object? sender, RoutedEventArgs e) =>
        SearchNext?.Invoke(this, EventArgs.Empty);

    private void PreviousButton_Click(object? sender, RoutedEventArgs e) =>
        SearchPrevious?.Invoke(this, EventArgs.Empty);
}
