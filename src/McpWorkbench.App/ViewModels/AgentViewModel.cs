using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed record AgentFilterOption(AgentKind? Kind, string Label);

public sealed record AgentStateFilterOption(AgentTaskState? State, string Label);

/// <summary>Agent 看板中的一行会话（包装统一任务模型，每秒刷新用时与最近动作）。</summary>
public sealed partial class AgentSessionRow : ObservableObject
{
    public string Key { get; }
    public AgentSession Session { get; private set; }

    [ObservableProperty] private string agentName = string.Empty;
    [ObservableProperty] private string title = string.Empty;
    [ObservableProperty] private string projectText = string.Empty;
    [ObservableProperty] private string stateText = string.Empty;
    [ObservableProperty] private Brush stateBackground = Ui.InfoBg;
    [ObservableProperty] private Brush stateForeground = Ui.InfoFg;
    [ObservableProperty] private string actionText = string.Empty;
    [ObservableProperty] private string elapsedText = string.Empty;
    [ObservableProperty] private string sourceText = string.Empty;
    [ObservableProperty] private string toolText = string.Empty;
    [ObservableProperty] private string metaText = string.Empty;
    [ObservableProperty] private string recentText = string.Empty;
    [ObservableProperty] private string serverText = string.Empty;
    [ObservableProperty] private bool hasServer;
    [ObservableProperty] private bool hasProject;
    [ObservableProperty] private bool hasRecent;
    [ObservableProperty] private int pid;
    [ObservableProperty] private bool canControlProcess;

    public AgentSessionRow(AgentSession session, DateTimeOffset now)
    {
        Key = session.Agent + ":" + session.SessionId;
        Session = session;
        Update(session, now);
    }

    public void Update(AgentSession session, DateTimeOffset now)
    {
        Session = session;
        AgentName = session.Agent.DisplayName();
        Title = string.IsNullOrWhiteSpace(session.Title) ? session.SessionId : session.Title;
        ProjectText = session.Project ?? string.Empty;
        HasProject = ProjectText.Length > 0;

        StateText = session.State.DisplayName();
        (StateBackground, StateForeground) = StateColors(session.State);

        ActionText = string.IsNullOrWhiteSpace(session.CurrentAction) ? "—" : session.CurrentAction;
        ElapsedText = FormatElapsed(session.Elapsed(now));
        SourceText = SourceLabel(session.Source);
        ServerText = session.Server ?? string.Empty;
        HasServer = ServerText.Length > 0;

        var toolParts = new List<string>();
        if (session.ToolCalls > 0) toolParts.Add("工具调用 " + session.ToolCalls);
        if (session.DeniedCalls > 0) toolParts.Add("拒绝 " + session.DeniedCalls);
        if (!string.IsNullOrWhiteSpace(session.LastTool)) toolParts.Add(session.LastTool);
        ToolText = toolParts.Count == 0 ? "—" : string.Join(" · ", toolParts);

        MetaText = "会话 " + ShortId(session.SessionId) + " · 更新 " + session.UpdatedAt.ToLocalTime().ToString("HH:mm:ss");

        var recent = session.RecentEvents.TakeLast(3).Select(e =>
        {
            var detail = !string.IsNullOrWhiteSpace(e.Tool) ? e.Tool : (!string.IsNullOrWhiteSpace(e.Message) ? e.Message : e.Type);
            return e.Ts.ToLocalTime().ToString("HH:mm:ss") + " " + Truncate(detail, 28);
        });
        RecentText = string.Join("  |  ", recent);
        HasRecent = RecentText.Length > 0;

        var processId = 0;
        if (session.SessionId.StartsWith("proc-", StringComparison.OrdinalIgnoreCase))
            int.TryParse(session.SessionId.AsSpan(5), out processId);
        Pid = processId;
        CanControlProcess = processId > 0;
    }

    private static (Brush Bg, Brush Fg) StateColors(AgentTaskState state) => state switch
    {
        AgentTaskState.WaitingForApproval => (Ui.MediumBg, Ui.MediumFg),
        AgentTaskState.Running => (Ui.AccentSoft, Ui.AccentFg),
        AgentTaskState.Queued => (Ui.InfoBg, Ui.InfoFg),
        AgentTaskState.Completed => (Ui.LowBg, Ui.LowFg),
        AgentTaskState.Failed => (Ui.HighBg, Ui.HighFg),
        _ => (Ui.InfoBg, Ui.InfoFg)
    };

    private static string SourceLabel(string source) => source switch
    {
        "bridge" => "托管桥",
        "hook" => "Hooks 端口",
        "log" => "日志适配器",
        "process" => "进程兜底",
        _ => source
    };

    private static string ShortId(string id) => id.Length > 16 ? id[..16] + "…" : id;

    private static string Truncate(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : (text.Length <= max ? text : text[..max]);

    private static string FormatElapsed(TimeSpan span)
    {
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
        return $"{span.Minutes:00}:{span.Seconds:00}";
    }
}

public partial class AgentViewModel : ObservableObject
{
    private readonly AgentMonitorService _monitor;
    private readonly AppBus _bus;
    private readonly IAppDialogs _dialogs;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, AgentSessionRow> _rows = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<AgentStateFilterOption> StateFilters { get; } = new()
    {
        new AgentStateFilterOption(null, "全部状态"),
        new AgentStateFilterOption(AgentTaskState.WaitingForApproval, "等待确认"),
        new AgentStateFilterOption(AgentTaskState.Running, "运行中"),
        new AgentStateFilterOption(AgentTaskState.Queued, "排队"),
        new AgentStateFilterOption(AgentTaskState.Failed, "失败"),
        new AgentStateFilterOption(AgentTaskState.Completed, "已完成")
    };

    public ObservableCollection<AgentFilterOption> AgentFilters { get; } = new()
    {
        new AgentFilterOption(null, "全部 Agent"),
        new AgentFilterOption(AgentKind.McpBridge, "McpWorkbench 托管桥"),
        new AgentFilterOption(AgentKind.ClaudeCode, "Claude Code"),
        new AgentFilterOption(AgentKind.Codex, "Codex CLI"),
        new AgentFilterOption(AgentKind.Cursor, "Cursor"),
        new AgentFilterOption(AgentKind.GeminiCli, "Gemini CLI"),
        new AgentFilterOption(AgentKind.Windsurf, "Windsurf"),
        new AgentFilterOption(AgentKind.Cline, "Cline"),
        new AgentFilterOption(AgentKind.OpenCode, "OpenCode"),
        new AgentFilterOption(AgentKind.Aider, "Aider"),
        new AgentFilterOption(AgentKind.Generic, "通用 Agent")
    };

    [ObservableProperty] private IReadOnlyList<AgentSessionRow> visibleRows = Array.Empty<AgentSessionRow>();
    [ObservableProperty] private AgentStateFilterOption? selectedStateFilter;
    [ObservableProperty] private AgentFilterOption? selectedAgentFilter;
    [ObservableProperty] private string summaryText = string.Empty;
    [ObservableProperty] private string hookStatusText = string.Empty;
    [ObservableProperty] private string sourceStatusText = string.Empty;
    [ObservableProperty] private string errorText = string.Empty;
    [ObservableProperty] private bool hasError;
    [ObservableProperty] private string hookUrl = string.Empty;
    [ObservableProperty] private string hookSampleText = string.Empty;
    [ObservableProperty] private bool isEmpty = true;

    public AgentViewModel(AgentMonitorService monitor, AppBus bus, IAppDialogs dialogs)
    {
        _monitor = monitor;
        _bus = bus;
        _dialogs = dialogs;
        SelectedStateFilter = StateFilters[0];
        SelectedAgentFilter = AgentFilters[0];
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (_, _) => RefreshCore();
        _timer.Start();
        RefreshCore();
    }

    partial void OnSelectedStateFilterChanged(AgentStateFilterOption? value) => RefreshCore();

    partial void OnSelectedAgentFilterChanged(AgentFilterOption? value) => RefreshCore();

    [RelayCommand]
    public Task RefreshAsync()
    {
        RefreshCore();
        return Task.CompletedTask;
    }

    private void RefreshCore()
    {
        try
        {
            var now = DateTimeOffset.Now;
            var snapshot = _monitor.GetSessions();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<AgentSessionRow>(snapshot.Count);
            foreach (var session in snapshot)
            {
                var key = session.Agent + ":" + session.SessionId;
                seen.Add(key);
                if (!_rows.TryGetValue(key, out var row))
                {
                    row = new AgentSessionRow(session, now);
                    _rows[key] = row;
                }
                else
                {
                    row.Update(session, now);
                }
                rows.Add(row);
            }
            foreach (var stale in _rows.Keys.Where(k => !seen.Contains(k)).ToList())
                _rows.Remove(stale);

            var stateFilter = SelectedStateFilter?.State;
            var agentFilter = SelectedAgentFilter?.Kind;
            var filtered = rows
                .Where(r => stateFilter is null || r.Session.State == stateFilter)
                .Where(r => agentFilter is null || r.Session.Agent == agentFilter)
                .ToList();
            VisibleRows = filtered;
            IsEmpty = filtered.Count == 0;

            var waiting = snapshot.Count(s => s.State == AgentTaskState.WaitingForApproval);
            var running = snapshot.Count(s => s.State == AgentTaskState.Running);
            var queued = snapshot.Count(s => s.State == AgentTaskState.Queued);
            var failed = snapshot.Count(s => s.State == AgentTaskState.Failed);
            var completed = snapshot.Count(s => s.State == AgentTaskState.Completed);
            SummaryText = $"共 {snapshot.Count} 个会话：运行中 {running} · 等待确认 {waiting} · 排队 {queued} · 失败 {failed} · 已完成 {completed}";

            var status = _monitor.GetStatus();
            if (!status.Running)
                HookStatusText = "本地 Agent 守护尚未启动";
            else if (status.HookListening)
                HookStatusText = $"Hooks 接收端口：监听中 · 127.0.0.1:{status.HookPort}";
            else
                HookStatusText = "Hooks 接收端口：未监听" + (string.IsNullOrWhiteSpace(status.HookError) ? string.Empty : "（" + status.HookError + "）");
            SourceStatusText = $"日志源：已发现 {status.WatchedSources} / {status.ConfiguredSources} 个目录 · 每 1 秒增量扫描";
            HookUrl = $"http://127.0.0.1:{status.HookPort}/hook/claude-code";
            HookSampleText = "curl -X POST " + HookUrl + " -H \"Content-Type: application/json\" -d \"{\\\"hook_event_name\\\":\\\"PermissionRequest\\\",\\\"session_id\\\":\\\"demo-1\\\",\\\"cwd\\\":\\\"C:\\\\\\\\work\\\\\\\\demo\\\"}\"";
            ErrorText = status.LastError ?? status.HookError ?? string.Empty;
            HasError = ErrorText.Length > 0;
        }
        catch (Exception ex)
        {
            ErrorText = "刷新 Agent 看板失败：" + ex.Message;
            HasError = true;
        }
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        var ok = await _dialogs.ConfirmAsync(
            "清空看板",
            "将清空看板上的全部 Agent 会话与本地活动记录（不影响各应用自身数据）。",
            "清空看板");
        if (!ok) return;
        _monitor.Clear();
        _rows.Clear();
        RefreshCore();
        _bus.Notify("已清空 Agent 看板");
    }

    [RelayCommand]
    private void CopyHookUrl()
    {
        try
        {
            Clipboard.SetText(HookUrl);
            _bus.Notify("已复制到剪贴板");
        }
        catch (Exception ex)
        {
            _bus.Notify("复制失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private void FocusWindow(AgentSessionRow? row)
    {
        if (row is null) return;
        if (row.Pid > 0)
        {
            if (WindowActivator.TryActivate(row.Pid))
            {
                _bus.Notify("已聚焦应用窗口");
                return;
            }
        }
        var processName = row.Session.Agent.ProcessName();
        if (processName.Length > 0 && WindowActivator.TryActivateAny(processName))
        {
            _bus.Notify("已聚焦应用窗口");
            return;
        }
        _bus.Notify("未找到可聚焦的应用窗口", true);
    }

    [RelayCommand]
    private async Task TerminateAsync(AgentSessionRow? row)
    {
        if (row is null) return;
        if (row.Pid <= 0)
        {
            _bus.Notify("该会话没有可控制的进程句柄，只能尝试切到对应应用窗口。", true);
            return;
        }
        var ok = await _dialogs.ConfirmAsync(
            "终止进程",
            $"将终止进程 PID {row.Pid}（{row.AgentName}）。未保存的工作可能丢失，确定继续吗？",
            "终止");
        if (!ok) return;
        try
        {
            using var process = Process.GetProcessById(row.Pid);
            process.Kill(entireProcessTree: true);
            _bus.Notify("已终止进程");
            RefreshCore();
        }
        catch (Exception ex)
        {
            _bus.Notify("终止失败：" + ex.Message, true);
        }
    }
}
