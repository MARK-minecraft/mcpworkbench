using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McpWorkbench.App.Dialogs;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed record NavItem(string Key, string Glyph, string Title);

public partial class MainViewModel : ObservableObject
{
    private readonly AppBus _bus;
    private CancellationTokenSource? _toastCts;

    public OverviewViewModel Overview { get; }
    public ServersViewModel Servers { get; }
    public TestBenchViewModel TestBench { get; }
    public AgentViewModel Agents { get; }
    public SnapshotsViewModel Snapshots { get; }
    public ExportsViewModel Exports { get; }
    public AuditViewModel Audit { get; }
    public SettingsViewModel Settings { get; }

    public IReadOnlyList<NavItem> NavItems { get; }
    public string DataDir { get; }
    public string VersionText { get; } = "v" + AppInfo.Version;

    [ObservableProperty] private NavItem selectedNav;
    [ObservableProperty] private object? currentPage;
    [ObservableProperty] private string toastMessage = string.Empty;
    [ObservableProperty] private bool toastVisible;
    [ObservableProperty] private bool toastIsError;

    public MainViewModel(
        WorkspacePaths paths,
        OverviewViewModel overview,
        ServersViewModel servers,
        TestBenchViewModel testBench,
        AgentViewModel agents,
        SnapshotsViewModel snapshots,
        ExportsViewModel exports,
        AuditViewModel audit,
        SettingsViewModel settings,
        AppBus bus,
        AgentMonitorService monitor)
    {
        Overview = overview;
        Servers = servers;
        TestBench = testBench;
        Agents = agents;
        Snapshots = snapshots;
        Exports = exports;
        Audit = audit;
        Settings = settings;
        _bus = bus;
        DataDir = paths.Root;
        NavItems = new[]
        {
            new NavItem("overview", "◉", "概览"),
            new NavItem("servers", "▤", "服务器"),
            new NavItem("testbench", "▷", "测试台"),
            new NavItem("agents", "◈", "Agent 看板"),
            new NavItem("snapshots", "◷", "快照中心"),
            new NavItem("exports", "⇄", "导出中心"),
            new NavItem("audit", "≡", "审计日志"),
            new NavItem("settings", "⚙", "设置")
        };
        selectedNav = NavItems[0];
        bus.Toast += ShowToast;
        monitor.NeedsAttention += OnAgentNeedsAttention;
    }

    /// <summary>Agent 会话进入“等待确认 / 失败”时：窗口内 Toast + 右下角浮窗提醒，点击跳到 Agent 看板。</summary>
    private void OnAgentNeedsAttention(AgentSession session)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(() =>
        {
            try
            {
                var needsApproval = session.State == AgentTaskState.WaitingForApproval;
                var title = needsApproval ? "需要确认" : "任务失败";
                var detail = !string.IsNullOrWhiteSpace(session.CurrentAction) ? session.CurrentAction : session.Title;
                ShowToast($"{title}：{session.Agent.DisplayName()} · {detail}", !needsApproval);
                new AgentAlertWindow(title, session.Agent.DisplayName(), session.Title + (detail.Length > 0 ? "\n" + detail : string.Empty), () =>
                {
                    ActivateMainWindow();
                    NavigateToAgents();
                }).Show();
            }
            catch
            {
                // 提醒失败不影响主流程
            }
        });
    }

    private static void ActivateMainWindow()
    {
        if (Application.Current?.MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
    }

    public void NavigateToAgents()
    {
        var item = NavItems.FirstOrDefault(n => n.Key == "agents");
        if (item is null) return;
        if (ReferenceEquals(SelectedNav, item)) _ = NavigateAsync(item);
        else SelectedNav = item;
    }

    public async Task InitializeAsync()
    {
        await NavigateAsync(NavItems[0]);
    }

    partial void OnSelectedNavChanged(NavItem value)
    {
        if (value is not null) _ = NavigateAsync(value);
    }

    private async Task NavigateAsync(NavItem item)
    {
        if (CurrentPage is TestBenchViewModel && item.Key != "testbench")
        {
            try { await TestBench.DisconnectSilentlyAsync(); } catch { /* 忽略断开异常 */ }
        }

        CurrentPage = item.Key switch
        {
            "overview" => Overview,
            "servers" => Servers,
            "testbench" => TestBench,
            "agents" => Agents,
            "snapshots" => Snapshots,
            "exports" => Exports,
            "audit" => Audit,
            "settings" => Settings,
            _ => Overview
        };

        try
        {
            switch (item.Key)
            {
                case "overview": await Overview.RefreshAsync(); break;
                case "servers": await Servers.RefreshAsync(); break;
                case "testbench": await TestBench.RefreshAsync(); break;
                case "agents": await Agents.RefreshAsync(); break;
                case "snapshots": await Snapshots.RefreshAsync(); break;
                case "exports": await Exports.RefreshAsync(); break;
                case "audit": await Audit.RefreshAsync(); break;
                case "settings": await Settings.RefreshAsync(); break;
            }
        }
        catch (Exception ex)
        {
            ShowToast("页面加载失败：" + ex.Message, true);
        }
    }

    private async void ShowToast(string message, bool isError)
    {
        ToastMessage = message;
        ToastIsError = isError;
        ToastVisible = true;
        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        try
        {
            await Task.Delay(isError ? 5000 : 3200, cts.Token);
            if (ReferenceEquals(_toastCts, cts)) ToastVisible = false;
        }
        catch (TaskCanceledException)
        {
            // 被新的提示顶替
        }
    }
}
