using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public partial class OverviewViewModel : ObservableObject
{
    private readonly ServerService _servers;
    private readonly IWorkbenchRepository _repo;
    private readonly IReadOnlyExportTargetRepository _targets;
    private readonly IAuditRepository _audit;
    private readonly WorkspacePaths _paths;

    public ObservableCollection<AuditRow> RecentAudit { get; } = new();
    public ObservableCollection<ServerRow> HighRiskServers { get; } = new();

    [ObservableProperty] private int totalServers;
    [ObservableProperty] private int enabledServers;
    [ObservableProperty] private int highRiskCount;
    [ObservableProperty] private int mediumRiskCount;
    [ObservableProperty] private int lowRiskCount;
    [ObservableProperty] private int snapshotCount;
    [ObservableProperty] private int exportTargetCount;
    [ObservableProperty] private int validationOk;
    [ObservableProperty] private int validationFailed;
    [ObservableProperty] private string transportSummary = "stdio 0 · SSE 0 · HTTP 0";
    [ObservableProperty] private string lastValidationText = "尚未执行批量校验";
    [ObservableProperty] private string riskSummary = "暂无服务";
    [ObservableProperty] private string dataDir = string.Empty;
    [ObservableProperty] private string highRiskHint = "当前没有高风险服务";
    [ObservableProperty] private string auditHint = "暂无审计记录";

    public OverviewViewModel(ServerService servers, IWorkbenchRepository repo, IReadOnlyExportTargetRepository targets, IAuditRepository audit, AppBus bus, WorkspacePaths paths)
    {
        _servers = servers;
        _repo = repo;
        _targets = targets;
        _audit = audit;
        _paths = paths;
        DataDir = paths.Root;
        bus.DataChanged += RefreshAsync;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var servers = (await _servers.GetAllAsync()).ToList();
            TotalServers = servers.Count;
            EnabledServers = servers.Count(s => s.Enabled);

            var levels = servers.ToDictionary(s => s.Id, s => RiskEngine.Assess(s).Level);
            HighRiskCount = levels.Values.Count(l => l == RiskLevel.High);
            MediumRiskCount = levels.Values.Count(l => l == RiskLevel.Medium);
            LowRiskCount = levels.Values.Count(l => l == RiskLevel.Low);
            TransportSummary = $"stdio {servers.Count(s => s.Transport == TransportKind.Stdio)} · SSE {servers.Count(s => s.Transport == TransportKind.Sse)} · HTTP {servers.Count(s => s.Transport == TransportKind.StreamableHttp)}";
            RiskSummary = $"高 {HighRiskCount} · 中 {MediumRiskCount} · 低 {LowRiskCount}";

            HighRiskServers.Clear();
            foreach (var server in servers.Where(s => RiskEngine.Assess(s).Level == RiskLevel.High).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
                HighRiskServers.Add(new ServerRow(server));
            HighRiskHint = HighRiskServers.Count == 0 ? "当前没有高风险服务" : $"共 {HighRiskServers.Count} 个高风险服务，启用、导出与工具调用前都会要求确认";

            SnapshotCount = (await _repo.GetSnapshotsAsync()).Count;
            ExportTargetCount = (await _targets.GetExportTargetsAsync()).Count;

            var latest = await _repo.GetLatestValidationItemsAsync();
            ValidationOk = latest.Count(i => i.Status == ValidationStatus.Ok);
            ValidationFailed = latest.Count(i => i.Status != ValidationStatus.Ok);
            if (latest.Count == 0)
            {
                LastValidationText = "尚未执行批量校验";
            }
            else
            {
                var runs = await _repo.GetValidationRunsAsync(1);
                var run = runs.FirstOrDefault();
                LastValidationText = run is null
                    ? $"{ValidationOk}/{latest.Count} 正常"
                    : $"{run.FinishedAt.ToLocalTime():MM-dd HH:mm} · {run.OkCount}/{run.Total} 正常 · 耗时 {run.DurationMs} ms";
            }

            var audits = await _audit.QueryAsync(limit: 8);
            RecentAudit.Clear();
            foreach (var entry in audits) RecentAudit.Add(new AuditRow(entry));
            AuditHint = RecentAudit.Count == 0 ? "暂无审计记录" : $"最近 {RecentAudit.Count} 条";
        }
        catch (Exception ex)
        {
            LastValidationText = "刷新失败：" + ex.Message;
        }
    }
}
