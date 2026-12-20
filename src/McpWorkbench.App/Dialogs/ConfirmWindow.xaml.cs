using System.Windows;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class ConfirmWindow : FluentWindow
{
    public ConfirmWindow(string title, string message, string confirmText, bool showCancel)
    {
        InitializeComponent();
        Bar.Title = title;
        MessageText.Text = message;
        OkButton.Content = confirmText;
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
