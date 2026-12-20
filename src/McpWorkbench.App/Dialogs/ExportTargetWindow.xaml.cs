using System.IO;
using System.Windows;
using McpWorkbench.App.ViewModels;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class ExportTargetWindow : FluentWindow
{
    private readonly ExportTargetEditViewModel _viewModel;

    public ExportTargetWindow(ExportTargetEditViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "选择宿主配置文件路径",
            Filter = "JSON 配置|*.json|所有文件|*.*",
            OverwritePrompt = false,
            CheckFileExists = false,
            AddExtension = false,
            FileName = Path.GetFileName(_viewModel.Path) is { Length: > 0 } name ? name : "mcp.json"
        };
        try
        {
            var directory = Path.GetDirectoryName(_viewModel.Path);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) dialog.InitialDirectory = directory;
        }
        catch
        {
            // 路径尚未写完时忽略
        }
        if (dialog.ShowDialog(this) == true) _viewModel.Path = dialog.FileName;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_viewModel.TryBuild()) DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
