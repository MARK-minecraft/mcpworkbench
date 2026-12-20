using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public partial class AuditViewModel : ObservableObject
{
    private readonly IAuditRepository _audit;
    private readonly IExportAuditSink _exportAudit;

    public ObservableCollection<AuditRow> Rows { get; } = new();
    public ObservableCollection<AuditRow> ExportRows { get; } = new();
    public IReadOnlyList<string> Levels { get; } = new[] { "全部", "info", "warn", "error" };

    [ObservableProperty] private string selectedLevel = "全部";
    [ObservableProperty] private string searchText = string.Empty;
    [ObservableProperty] private string statusText = string.Empty;
    [ObservableProperty] private string exportStatusText = "暂无导出审计记录";
    [ObservableProperty] private AuditRow? selectedAudit;

    public AuditViewModel(IAuditRepository audit, IExportAuditSink exportAudit, AppBus bus)
    {
        _audit = audit;
        _exportAudit = exportAudit;
        bus.DataChanged += RefreshAsync;
    }

    partial void OnSelectedLevelChanged(string value) => _ = RefreshAsync();
    partial void OnSearchTextChanged(string value) => _ = RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var level = SelectedLevel == "全部" ? null : SelectedLevel;
            var search = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
            var entries = await _audit.QueryAsync(limit: 300, level: level, search: search);
            Rows.Clear();
            foreach (var entry in entries) Rows.Add(new AuditRow(entry));
            SelectedAudit = Rows.FirstOrDefault();
            StatusText = $"主库审计日志：显示最近 {Rows.Count} 条（上限 300 条）";

            var exportEntries = await _exportAudit.ReadRecentAsync(100);
            ExportRows.Clear();
            foreach (var entry in exportEntries) ExportRows.Add(new AuditRow(entry));
            ExportStatusText = ExportRows.Count == 0
                ? "暂无导出审计记录"
                : $"导出审计（独立 JSONL 文件，最近 {ExportRows.Count} 条，不写入主库）";
        }
        catch (Exception ex)
        {
            StatusText = "加载审计日志失败：" + ex.Message;
        }
    }
}
