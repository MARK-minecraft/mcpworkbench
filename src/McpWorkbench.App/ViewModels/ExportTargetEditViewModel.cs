using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed record HostOption(HostType Value, string Label);

public partial class ExportTargetEditViewModel : ObservableObject
{
    private readonly ExportTarget? _existing;
    private readonly List<ExportTarget> _defaults;

    public string WindowTitle { get; }
    public IReadOnlyList<HostOption> HostOptions { get; } = new[]
    {
        new HostOption(HostType.ClaudeDesktop, "Claude Desktop"),
        new HostOption(HostType.Cursor, "Cursor"),
        new HostOption(HostType.VSCode, "VS Code"),
        new HostOption(HostType.Windsurf, "Windsurf")
    };
    public IReadOnlyList<string> Scopes { get; } = new[] { "user", "workspace" };

    [ObservableProperty] private HostOption selectedHostOption;
    [ObservableProperty] private string path = string.Empty;
    [ObservableProperty] private string selectedScope = "user";
    [ObservableProperty] private bool managed;
    [ObservableProperty] private bool enabled = true;
    [ObservableProperty] private string errorText = string.Empty;

    public ExportTarget? Result { get; private set; }

    public ExportTargetEditViewModel(ExportTarget? existing)
    {
        _existing = existing is null ? null : new ExportTarget
        {
            Id = existing.Id,
            Host = existing.Host,
            Path = existing.Path,
            Scope = existing.Scope,
            Managed = existing.Managed,
            Enabled = existing.Enabled
        };
        _defaults = DefaultExportTargets.Build();
        WindowTitle = existing is null ? "添加导出目标" : "编辑导出目标";
        selectedHostOption = HostOptions.FirstOrDefault(h => h.Value == existing?.Host) ?? HostOptions[0];
        path = existing?.Path ?? DefaultPathFor(selectedHostOption.Value);
        selectedScope = existing?.Scope == "workspace" ? "workspace" : "user";
        managed = existing?.Managed ?? false;
        enabled = existing?.Enabled ?? true;
    }

    private string DefaultPathFor(HostType host) => _defaults.FirstOrDefault(d => d.Host == host)?.Path ?? string.Empty;

    partial void OnSelectedHostOptionChanged(HostOption value)
    {
        if (value is null) return;
        // 新建时跟随宿主切换默认路径；用户手工改过的路径不覆盖
        var isDefaultOrEmpty = string.IsNullOrWhiteSpace(Path) || _defaults.Any(d => string.Equals(d.Path, Path, StringComparison.OrdinalIgnoreCase));
        if (isDefaultOrEmpty)
        {
            Path = DefaultPathFor(value.Value);
            SelectedScope = value.Value == HostType.VSCode ? "workspace" : "user";
        }
    }

    public bool TryBuild()
    {
        ErrorText = string.Empty;
        var trimmed = (Path ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            ErrorText = "请填写宿主配置文件的完整路径";
            return false;
        }
        try
        {
            trimmed = System.IO.Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ErrorText = "路径格式无效：" + ex.Message;
            return false;
        }
        Result = new ExportTarget
        {
            Id = _existing?.Id ?? Guid.NewGuid().ToString("N"),
            Host = SelectedHostOption?.Value ?? HostType.ClaudeDesktop,
            Path = trimmed,
            Scope = SelectedScope == "workspace" ? "workspace" : "user",
            Managed = Managed,
            Enabled = Enabled
        };
        return true;
    }
}
