using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Windows.Media;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed class SnapshotRow
{
    public SnapshotInfo Info { get; }

    public SnapshotRow(SnapshotInfo info) => Info = info;

    public long Id => Info.Id;
    public string Label => $"#{Info.Id} · {Info.CreatedAt.ToLocalTime():MM-dd HH:mm:ss} · {Info.Note}（{Info.ServerCount} 个服务）";
}

public sealed class ChangeRow
{
    public string KindText { get; init; } = string.Empty;
    public Brush KindForeground { get; init; } = Ui.MutedFg;
    public Brush KindBackground { get; init; } = Ui.InfoBg;
    public string Title { get; init; } = string.Empty;
    public string Details { get; init; } = string.Empty;
    public bool HasDetails => Details.Length > 0;
}

public partial class SnapshotsViewModel : ObservableObject
{
    private readonly SnapshotService _snapshots;
    private readonly IAppDialogs _dialogs;
    private readonly AppBus _bus;

    public ObservableCollection<SnapshotRow> Snapshots { get; } = new();
    public ObservableCollection<ChangeRow> Changes { get; } = new();

    [ObservableProperty] private SnapshotRow? baseSnapshot;
    [ObservableProperty] private SnapshotRow? targetSnapshot;
    [ObservableProperty] private string note = string.Empty;
    [ObservableProperty] private string diffSummary = "选择基准快照与目标快照后点击“对比预览”。";
    [ObservableProperty] private bool hasDiff;
    [ObservableProperty] private string rollbackInfo = string.Empty;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string statusText = "加载中…";

    public SnapshotsViewModel(SnapshotService snapshots, IAppDialogs dialogs, AppBus bus)
    {
        _snapshots = snapshots;
        _dialogs = dialogs;
        _bus = bus;
        bus.DataChanged += RefreshAsync;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var previousBase = BaseSnapshot?.Id;
            var previousTarget = TargetSnapshot?.Id;
            var list = await _snapshots.GetSnapshotsAsync();
            Snapshots.Clear();
            foreach (var snapshot in list) Snapshots.Add(new SnapshotRow(snapshot));

            BaseSnapshot = Snapshots.FirstOrDefault(s => s.Id == previousBase) ?? Snapshots.LastOrDefault();
            TargetSnapshot = Snapshots.FirstOrDefault(s => s.Id == previousTarget) ?? Snapshots.FirstOrDefault();
            StatusText = Snapshots.Count == 0
                ? "还没有任何快照。导入、删除、回滚前会自动创建快照，也可以手动创建。"
                : $"共 {Snapshots.Count} 个快照；回滚目标取“基准快照”。";
        }
        catch (Exception ex)
        {
            StatusText = "加载快照失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task CreateSnapshotAsync()
    {
        try
        {
            var text = string.IsNullOrWhiteSpace(Note) ? "手动快照" : Note.Trim();
            var snapshot = await _snapshots.CreateAsync(text);
            Note = string.Empty;
            _bus.Notify($"已创建快照 #{snapshot.Id}（{snapshot.ServerCount} 个服务）");
            await RefreshAsync();
            TargetSnapshot = Snapshots.FirstOrDefault(s => s.Id == snapshot.Id) ?? TargetSnapshot;
            await _bus.NotifyDataChangedAsync();
        }
        catch (Exception ex)
        {
            _bus.Notify("创建快照失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task DiffAsync()
    {
        if (BaseSnapshot is null || TargetSnapshot is null)
        {
            _bus.Notify("请先选择基准快照与目标快照", true);
            return;
        }
        IsBusy = true;
        try
        {
            var diff = await _snapshots.DiffAsync(BaseSnapshot.Id, TargetSnapshot.Id);
            Changes.Clear();
            foreach (var change in diff.Added)
            {
                Changes.Add(new ChangeRow
                {
                    KindText = "新增",
                    KindForeground = Ui.GreenFg,
                    KindBackground = Ui.LowBg,
                    Title = $"新增服务“{change.NewName}”（{change.NewLevel}）"
                });
            }
            foreach (var change in diff.Removed)
            {
                Changes.Add(new ChangeRow
                {
                    KindText = "删除",
                    KindForeground = Ui.HighFg,
                    KindBackground = Ui.HighBg,
                    Title = $"删除服务“{change.OldName}”（{change.OldLevel}）"
                });
            }
            foreach (var change in diff.Modified)
            {
                var details = string.Join("\n", change.Fields.Select(f =>
                    $"    {f.Field}：{Shorten(f.OldValue)} → {Shorten(f.NewValue)}"));
                Changes.Add(new ChangeRow
                {
                    KindText = "修改",
                    KindForeground = Ui.MediumFg,
                    KindBackground = Ui.MediumBg,
                    Title = $"修改服务“{change.NewName}”（{change.OldLevel} → {change.NewLevel}）",
                    Details = details
                });
            }
            HasDiff = diff.HasChanges;
            DiffSummary = diff.HasChanges
                ? $"快照 #{diff.FromSnapshotId} → #{diff.ToSnapshotId}：新增 {diff.Added.Count} · 删除 {diff.Removed.Count} · 修改 {diff.Modified.Count}（机密值仅显示掩码）"
                : $"快照 #{diff.FromSnapshotId} 与 #{diff.ToSnapshotId} 内容一致，没有差异。";
        }
        catch (Exception ex)
        {
            _bus.Notify("对比失败：" + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RollbackAsync()
    {
        if (BaseSnapshot is null)
        {
            _bus.Notify("请先在“基准快照”中选择要回滚到的快照", true);
            return;
        }
        var target = BaseSnapshot;
        var confirmed = await _dialogs.ConfirmAsync(
            "回滚到快照",
            $"将把主库整体回滚到快照 #{target.Id}（{target.Info.Note}，{target.Info.ServerCount} 个服务）。\n\n" +
            "回滚前会自动创建一个“回滚前自动快照”，当前未保存为快照的修改将被覆盖。确定继续？",
            "回滚");
        if (!confirmed) return;
        IsBusy = true;
        try
        {
            var result = await _snapshots.RollbackAsync(target.Id);
            RollbackInfo = $"已回滚到快照 #{result.Target.Id}，恢复 {result.RestoredCount} 个服务；回滚前已自动留档快照 #{result.PreRollback.Id}。";
            Changes.Clear();
            HasDiff = false;
            DiffSummary = "回滚已完成，可重新选择快照进行对比。";
            _bus.Notify($"回滚完成：恢复 {result.RestoredCount} 个服务，回滚前快照 #{result.PreRollback.Id}");
            await RefreshAsync();
            await _bus.NotifyDataChangedAsync();
        }
        catch (Exception ex)
        {
            _bus.Notify("回滚失败：" + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Shorten(string? value)
    {
        var text = (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", " ⏎ ");
        if (text.Length == 0) return "（空）";
        return text.Length <= 70 ? text : text[..70] + "…";
    }
}
