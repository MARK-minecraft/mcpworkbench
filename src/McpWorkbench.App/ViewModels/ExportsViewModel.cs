using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Windows.Media;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed class ExportTargetRow
{
    public ExportTarget Model { get; }

    public ExportTargetRow(ExportTarget model) => Model = model;

    public string Id => Model.Id;
    public string HostText => Model.Host.DisplayName();
    public string Path => Model.Path;
    public string ScopeText => Model.Scope == "workspace" ? "工作区" : "用户";
    public string ModeText => Model.Managed ? "托管模式（经桥接）" : "兼容模式（直写命令）";
    public bool Enabled => Model.Enabled;
    public string EnabledText => Model.Enabled ? "已启用" : "已停用";
    public Brush EnabledBackground => Model.Enabled ? Ui.LowBg : Ui.InfoBg;
    public Brush EnabledForeground => Model.Enabled ? Ui.LowFg : Ui.InfoFg;
    public Brush ModeForeground => Model.Managed ? Ui.AccentFg : Ui.InfoFg;
}

public sealed class DiffLineRow
{
    public string Prefix { get; init; } = " ";
    public string Text { get; init; } = string.Empty;
    public string Display => Prefix + Text;
    public Brush Foreground { get; init; } = Ui.TextFg;
    public Brush Background { get; init; } = Brushes.Transparent;
}

public partial class ExportsViewModel : ObservableObject
{
    private readonly ExportService _exports;
    private readonly IExportTargetRepository _targets;
    private readonly IExportAuditSink _exportAudit;
    private readonly SettingsService _settings;
    private readonly IAppDialogs _dialogs;
    private readonly AppBus _bus;

    public ObservableCollection<ExportTargetRow> Targets { get; } = new();
    public ObservableCollection<DiffLineRow> PreviewDiff { get; } = new();
    public ObservableCollection<AuditRow> ExportAuditRows { get; } = new();

    [ObservableProperty] private ExportTargetRow? selectedTarget;
    [ObservableProperty] private string statusText = "加载中…";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool showPreview;
    [ObservableProperty] private string previewSummary = string.Empty;
    [ObservableProperty] private string previewWarnings = string.Empty;
    [ObservableProperty] private bool hasPreviewWarnings;
    [ObservableProperty] private string previewHighRisk = string.Empty;
    [ObservableProperty] private bool hasPreviewHighRisk;
    [ObservableProperty] private string previewOldText = string.Empty;
    [ObservableProperty] private string previewNewText = string.Empty;
    [ObservableProperty] private string lastResultText = string.Empty;
    [ObservableProperty] private string auditHint = "暂无导出审计记录";

    public ExportsViewModel(
        ExportService exports,
        IExportTargetRepository targets,
        IExportAuditSink exportAudit,
        SettingsService settings,
        IAppDialogs dialogs,
        AppBus bus)
    {
        _exports = exports;
        _targets = targets;
        _exportAudit = exportAudit;
        _settings = settings;
        _dialogs = dialogs;
        _bus = bus;
        bus.DataChanged += RefreshAsync;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var previous = SelectedTarget?.Id;
            var list = await _targets.GetExportTargetsAsync();
            Targets.Clear();
            foreach (var target in list) Targets.Add(new ExportTargetRow(target));
            SelectedTarget = Targets.FirstOrDefault(t => t.Id == previous) ?? Targets.FirstOrDefault();
            StatusText = Targets.Count == 0
                ? "还没有导出目标。点击“添加目标”选择宿主与配置文件路径。"
                : $"共 {Targets.Count} 个导出目标，已启用 {Targets.Count(t => t.Enabled)} 个。";

            var audit = await _exportAudit.ReadRecentAsync(50);
            ExportAuditRows.Clear();
            foreach (var entry in audit) ExportAuditRows.Add(new AuditRow(entry));
            AuditHint = ExportAuditRows.Count == 0 ? "暂无导出审计记录" : $"最近 {ExportAuditRows.Count} 条导出审计（独立 JSONL 文件）";
        }
        catch (Exception ex)
        {
            StatusText = "加载导出目标失败：" + ex.Message;
        }
    }

    partial void OnSelectedTargetChanged(ExportTargetRow? oldValue, ExportTargetRow? newValue)
    {
        // 刷新列表后同 Id 的行对象会重建，此时保留已生成的预览内容
        if (oldValue is not null && newValue is not null && oldValue.Id == newValue.Id) return;
        ShowPreview = false;
        PreviewDiff.Clear();
        PreviewSummary = string.Empty;
        PreviewWarnings = string.Empty;
        HasPreviewWarnings = false;
        PreviewHighRisk = string.Empty;
        HasPreviewHighRisk = false;
        PreviewOldText = string.Empty;
        PreviewNewText = string.Empty;
    }

    [RelayCommand]
    private async Task AddTargetAsync()
    {
        var created = await _dialogs.ShowExportTargetEditorAsync(null);
        if (created is null) return;
        try
        {
            await _targets.UpsertExportTargetAsync(created);
            _bus.Notify($"已添加导出目标：{created.Host.DisplayName()}");
            await RefreshAsync();
            SelectedTarget = Targets.FirstOrDefault(t => t.Id == created.Id) ?? SelectedTarget;
        }
        catch (Exception ex)
        {
            _bus.Notify("添加导出目标失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task EditTargetAsync(ExportTargetRow? row)
    {
        if (row is null) return;
        var edited = await _dialogs.ShowExportTargetEditorAsync(row.Model);
        if (edited is null) return;
        try
        {
            await _targets.UpsertExportTargetAsync(edited);
            _bus.Notify("已更新导出目标");
            await RefreshAsync();
            SelectedTarget = Targets.FirstOrDefault(t => t.Id == edited.Id) ?? SelectedTarget;
        }
        catch (Exception ex)
        {
            _bus.Notify("更新导出目标失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task DeleteTargetAsync(ExportTargetRow? row)
    {
        if (row is null) return;
        var ok = await _dialogs.ConfirmAsync("删除导出目标", $"将删除导出目标“{row.HostText} → {row.Path}”。\n只删除工作台内的目标记录，不会删除宿主配置文件。", "删除");
        if (!ok) return;
        try
        {
            await _targets.DeleteExportTargetAsync(row.Id);
            _bus.Notify("已删除导出目标");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _bus.Notify("删除导出目标失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync(ExportTargetRow? row)
    {
        if (row is null) return;
        var target = CloneTarget(row.Model);
        target.Enabled = !target.Enabled;
        try
        {
            await _targets.UpsertExportTargetAsync(target);
            _bus.Notify(target.Enabled ? "导出目标已启用" : "导出目标已停用");
            await RefreshAsync();
            SelectedTarget = Targets.FirstOrDefault(t => t.Id == target.Id) ?? SelectedTarget;
        }
        catch (Exception ex)
        {
            _bus.Notify("切换状态失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ToggleManagedAsync(ExportTargetRow? row)
    {
        if (row is null) return;
        var target = CloneTarget(row.Model);
        target.Managed = !target.Managed;
        try
        {
            await _targets.UpsertExportTargetAsync(target);
            _bus.Notify(target.Managed ? "已切换为托管模式（导出桥接命令）" : "已切换为兼容模式（直接写入命令）");
            await RefreshAsync();
            SelectedTarget = Targets.FirstOrDefault(t => t.Id == target.Id) ?? SelectedTarget;
        }
        catch (Exception ex)
        {
            _bus.Notify("切换模式失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task PreviewAsync()
    {
        var row = SelectedTarget;
        if (row is null)
        {
            _bus.Notify("请先选择导出目标", true);
            return;
        }
        IsBusy = true;
        try
        {
            var settings = await _settings.LoadAsync();
            var preview = await _exports.PreviewAsync(row.Id, settings.MaskStyle);
            PreviewSummary =
                $"{preview.Target.Host.DisplayName()} → {preview.Target.Path}\n" +
                $"将导出 {preview.ExportedCount} 个已启用服务" +
                (preview.RequiresHighRiskConfirmation ? $"，其中高风险 {preview.HighRiskServers.Count} 个（导出前会要求确认）" : string.Empty) +
                "；" +
                (!preview.TargetEnabled ? "目标处于停用状态，请先启用。" :
                    !preview.TargetExists ? "目标文件不存在，将新建。" :
                    preview.HasChanges ? "目标文件将发生变化。" : "目标文件已是导出结果（幂等，无需写入）。");
            HasPreviewWarnings = preview.Warnings.Count > 0;
            PreviewWarnings = string.Join("\n", preview.Warnings.Select(w => "⚠ " + w));
            HasPreviewHighRisk = preview.HighRiskServers.Count > 0;
            PreviewHighRisk = string.Join("\n", preview.HighRiskServers.Select(h =>
                $"⚠ {h.ServerName}（{RiskEngine.DisplayName(h.Level)}）：{string.Join("、", h.Tags.Select(t => t.DisplayName()))}"));
            PreviewOldText = string.IsNullOrEmpty(preview.MaskedOldText) ? "（目标文件不存在）" : preview.MaskedOldText;
            PreviewNewText = preview.MaskedNewText;
            PreviewDiff.Clear();
            foreach (var line in preview.DiffLines)
            {
                var rowLine = line.Kind switch
                {
                    "add" => new DiffLineRow { Prefix = "+ ", Text = line.Text, Foreground = Ui.GreenFg, Background = Ui.LowBg },
                    "del" => new DiffLineRow { Prefix = "- ", Text = line.Text, Foreground = Ui.HighFg, Background = Ui.HighBg },
                    "hunk" => new DiffLineRow { Prefix = "@@ ", Text = line.Text, Foreground = Ui.AccentFg, Background = Ui.InfoBg },
                    _ => new DiffLineRow { Prefix = "  ", Text = line.Text, Foreground = Ui.MutedFg }
                };
                PreviewDiff.Add(rowLine);
            }
            ShowPreview = true;
        }
        catch (ExportException ex)
        {
            _bus.Notify("预览失败：" + ex.Message, true);
            LastResultText = "预览失败：" + ex.Message;
        }
        catch (Exception ex)
        {
            _bus.Notify("预览失败：" + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        var row = SelectedTarget;
        if (row is null)
        {
            _bus.Notify("请先选择导出目标", true);
            return;
        }
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await _exports.ExportAsync(row.Id);
            LastResultText = result.Skipped
                ? $"未发生变化，已跳过写入：{result.OutputPath}（{result.ServerCount} 个服务，{result.Bytes} 字节）。"
                : $"导出完成：{result.OutputPath}\n共 {result.ServerCount} 个服务，{result.Bytes} 字节。" +
                  (result.BackupPath is null ? string.Empty : $"\n旧文件备份：{result.BackupPath}") +
                  (result.HighRiskConfirmed ? "\n高风险服务已在确认后导出。" : string.Empty);
            _bus.Notify(result.Skipped ? "导出跳过：目标文件已是最新" : "导出完成");
        }
        catch (ExportCancelledException ex)
        {
            LastResultText = ex.Message;
            _bus.Notify(ex.Message, true);
        }
        catch (ExportException ex)
        {
            LastResultText = "导出失败：" + ex.Message;
            _bus.Notify("导出失败：" + ex.Message, true);
        }
        catch (Exception ex)
        {
            LastResultText = "导出失败：" + ex.Message;
            _bus.Notify("导出失败：" + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync();
        if (SelectedTarget is not null && ShowPreview) await PreviewAsync();
    }

    private static ExportTarget CloneTarget(ExportTarget target) => new()
    {
        Id = target.Id,
        Host = target.Host,
        Path = target.Path,
        Scope = target.Scope,
        Managed = target.Managed,
        Enabled = target.Enabled
    };
}
