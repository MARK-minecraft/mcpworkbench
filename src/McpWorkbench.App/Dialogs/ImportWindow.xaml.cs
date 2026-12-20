using System.Windows;
using McpWorkbench.App.ViewModels;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class ImportWindow : FluentWindow
{
    public ImportWindow(ImportWizardViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
