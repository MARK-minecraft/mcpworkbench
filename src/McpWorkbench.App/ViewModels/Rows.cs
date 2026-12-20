using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

/// <summary>审计日志行（主库或导出 JSONL 共用）。</summary>
public sealed class AuditRow
{
    public AuditEntry Entry { get; }

    public AuditRow(AuditEntry entry) => Entry = entry;

    public string TimeText => Entry.Ts.ToLocalTime().ToString("MM-dd HH:mm:ss");
    public string Event => Entry.Event;
    public string ServerId => string.IsNullOrWhiteSpace(Entry.ServerId) ? "—" : Entry.ServerId!;
    public string Source => Entry.Source;
    public string LevelText => Ui.LevelText(Entry.Level);
    public Brush LevelBackground => Ui.LevelBg(Entry.Level);
    public Brush LevelForeground => Ui.LevelFg(Entry.Level);

    public string Detail => Pretty(Entry.DetailJson);

    private static string Pretty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        try
        {
            var node = JsonNode.Parse(json);
            return node is null
                ? json
                : node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}

/// <summary>服务器列表行：携带风险徽标、启用状态与最近一次校验结果。</summary>
public partial class ServerRow : ObservableObject
{
    public ServerDefinition Model { get; private set; }

    public ServerRow(ServerDefinition model, ValidationItem? lastValidation = null)
    {
        Model = model;
        enabled = model.Enabled;
        ApplyValidation(lastValidation);
    }

    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Description => Model.Description;
    public string TransportText => Model.Transport.DisplayName();
    public string Summary => Model.Transport != TransportKind.Stdio
        ? Model.Url
        : (Model.Args.Count == 0 ? Model.Command : Model.Command + " " + string.Join(" ", Model.Args));

    public RiskLevel RiskLevel => RiskEngine.Assess(Model).Level;
    public string RiskText => RiskEngine.DisplayName(RiskLevel);
    public Brush RiskBackground => Ui.RiskBg(RiskLevel);
    public Brush RiskForeground => Ui.RiskFg(RiskLevel);
    public string RiskTooltip => string.Join("\n", RiskEngine.Assess(Model).Reasons);

    public string EnvSummary => Model.Transport != TransportKind.Stdio
        ? $"{Model.Headers.Count} 请求头（{Model.Headers.Count(h => h.IsSecret)} 机密）"
        : $"{Model.Env.Count} 环境变量（{Model.Env.Count(e => e.IsSecret)} 机密）";

    public string PolicySummary => Model.ToolAllowList.Count == 0 && Model.ToolDenyList.Count == 0
        ? "策略：未限制"
        : $"策略：允许 {Model.ToolAllowList.Count} · 拒绝 {Model.ToolDenyList.Count}";

    [ObservableProperty] private bool enabled;
    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private ValidationStatus? lastStatus;
    [ObservableProperty] private string lastValidationText = "未校验";
    [ObservableProperty] private string validationDetail = string.Empty;
    [ObservableProperty] private Brush lastStatusBrush = Ui.MutedFg;

    public void UpdateModel(ServerDefinition model)
    {
        Model = model;
        Enabled = model.Enabled;
        OnPropertyChanged(string.Empty);
    }

    public void ApplyValidation(ValidationItem? item)
    {
        if (item is null)
        {
            LastStatus = null;
            LastValidationText = "未校验";
            ValidationDetail = "尚未执行批量校验";
            LastStatusBrush = Ui.MutedFg;
            return;
        }
        LastStatus = item.Status;
        LastStatusBrush = Ui.StatusFg(item.Status);
        LastValidationText = item.Status == ValidationStatus.Ok
            ? $"正常 · {item.LatencyMs} ms · {item.ToolCount} 个工具"
            : $"{item.Status.DisplayName()} · {item.LatencyMs} ms";
        ValidationDetail = string.Join("\n", new[]
        {
            $"状态：{item.Status.DisplayName()}",
            $"延迟：{item.LatencyMs} ms，工具数：{item.ToolCount}",
            string.IsNullOrWhiteSpace(item.Error) ? string.Empty : "错误：" + item.Error,
            string.IsNullOrWhiteSpace(item.StderrExcerpt) ? string.Empty : "stderr 摘要：\n" + item.StderrExcerpt
        }.Where(x => x.Length > 0));
    }
}
