using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

/// <summary>粘贴一行启动命令，按 Windows 命令行规则解析为默认停用的 stdio 服务草稿。</summary>
public partial class QuickAddViewModel : ObservableObject
{
    [ObservableProperty] private string name = string.Empty;
    [ObservableProperty] private string commandLine = string.Empty;
    [ObservableProperty] private string previewText = string.Empty;
    [ObservableProperty] private string errorText = string.Empty;

    public ServerDefinition? Result { get; private set; }
    public event Action<bool>? RequestClose;

    public QuickAddViewModel()
    {
        UpdatePreview();
    }

    partial void OnNameChanged(string value) => UpdatePreview();
    partial void OnCommandLineChanged(string value) => UpdatePreview();

    private void UpdatePreview()
    {
        if (string.IsNullOrWhiteSpace(CommandLine))
        {
            ErrorText = string.Empty;
            PreviewText = "粘贴一行启动命令，例如：npx -y @modelcontextprotocol/server-filesystem C:\\MCP\\Workspace";
            return;
        }
        if (!CommandLineParser.TryParse(CommandLine, out var command, out var args, out var error))
        {
            ErrorText = error;
            PreviewText = string.Empty;
            return;
        }
        var draft = CommandLineParser.ToServerDraft(Name, CommandLine, out _);
        ErrorText = string.Empty;
        var argText = args.Count == 0 ? "（无）" : string.Join(" ", args);
        PreviewText = $"命令：{command}\n参数：{argText}\n服务名称：{draft?.Name ?? string.Empty}";
    }

    [RelayCommand]
    private void Confirm()
    {
        var draft = CommandLineParser.ToServerDraft(Name, CommandLine, out var error);
        if (draft is null)
        {
            ErrorText = error;
            return;
        }
        Result = draft;
        RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);
}
