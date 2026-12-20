using System.Windows;
using System.Windows.Controls;
using McpWorkbench.App.ViewModels;

namespace McpWorkbench.App.Pages;

public partial class ServersPage : UserControl
{
    public ServersPage()
    {
        InitializeComponent();
    }

    private void OnToggleEnabledClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ServerRow row }) return;
        if (DataContext is not ServersViewModel vm) return;
        if (vm.ToggleEnabledCommand.CanExecute(row)) vm.ToggleEnabledCommand.Execute(row);
    }
}
