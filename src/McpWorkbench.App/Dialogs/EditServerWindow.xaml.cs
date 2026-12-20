using McpWorkbench.App.ViewModels;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class EditServerWindow : FluentWindow
{
    public EditServerWindow(EditServerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
