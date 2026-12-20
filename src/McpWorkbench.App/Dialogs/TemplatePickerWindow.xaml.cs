using System.Windows;
using McpWorkbench.App.ViewModels;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class TemplatePickerWindow : FluentWindow
{
    public TemplatePickerWindow(TemplatePickerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
