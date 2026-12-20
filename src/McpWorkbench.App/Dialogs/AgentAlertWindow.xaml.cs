using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace McpWorkbench.App.Dialogs;

/// <summary>右下角浮现的 Agent 提醒卡片（非激活、置顶、自动消失），点击后跳到 Agent 看板。</summary>
public partial class AgentAlertWindow : Window
{
    private readonly DispatcherTimer _timer;
    private readonly Action? _onClick;

    public AgentAlertWindow(string title, string agentName, string body, Action? onClick = null)
    {
        InitializeComponent();
        _onClick = onClick;
        TitleText.Text = title;
        AgentText.Text = agentName;
        BodyText.Text = body;
        Loaded += (_, _) => Position();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
        _timer.Tick += (_, _) => Close();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void Position()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 4;
        Top = area.Bottom - ActualHeight - 12;
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        try { _onClick?.Invoke(); }
        finally { Close(); }
    }
}
