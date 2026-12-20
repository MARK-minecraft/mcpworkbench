using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

/// <summary>从内置常用 MCP 服务模板中挑选一个，作为新建服务草稿的来源。</summary>
public partial class TemplatePickerViewModel : ObservableObject
{
    public IReadOnlyList<ServerTemplate> Templates { get; } = ServerTemplateCatalog.All;

    [ObservableProperty] private ServerTemplate? selectedTemplate;

    public event Action<bool>? RequestClose;

    public TemplatePickerViewModel()
    {
        selectedTemplate = Templates.FirstOrDefault();
    }

    [RelayCommand]
    private void Confirm()
    {
        if (SelectedTemplate is not null) RequestClose?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);
}
