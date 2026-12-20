using System.Windows;
using McpWorkbench.App.ViewModels;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class QuickAddWindow : FluentWindow
{
    public QuickAddWindow(QuickAddViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
