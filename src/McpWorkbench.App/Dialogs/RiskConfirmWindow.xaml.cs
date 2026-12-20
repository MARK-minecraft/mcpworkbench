using System.Windows;
using System.Windows.Media;
using McpWorkbench.App.ViewModels;
using McpWorkbench.Core;
using Wpf.Ui.Controls;

namespace McpWorkbench.App.Dialogs;

public partial class RiskConfirmWindow : FluentWindow
{
    public RiskConfirmWindow(RiskConfirmationRequest request)
    {
        InitializeComponent();
        Bar.Title = "高风险操作确认";
        MessageText.Text = request.Message;

        var rows = new List<RiskDisplayRow>();
        for (var i = 0; i < request.Servers.Count; i++)
        {
            var server = request.Servers[i];
            var assessment = i < request.Assessments.Count ? request.Assessments[i] : RiskEngine.Assess(server);
            rows.Add(new RiskDisplayRow
            {
                Name = server.Name,
                LevelText = RiskEngine.DisplayName(assessment.Level),
                Tags = assessment.Tags.Count == 0 ? "无风险标签" : string.Join(" · ", assessment.Tags.Select(t => t.DisplayName())),
                Reasons = string.Join("\n", assessment.Reasons),
                Background = Ui.RiskBg(assessment.Level),
                Foreground = Ui.RiskFg(assessment.Level)
            });
        }
        Items.ItemsSource = rows;
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private sealed class RiskDisplayRow
    {
        public string Name { get; init; } = string.Empty;
        public string LevelText { get; init; } = string.Empty;
        public string Tags { get; init; } = string.Empty;
        public string Reasons { get; init; } = string.Empty;
        public Brush Background { get; init; } = Brushes.Transparent;
        public Brush Foreground { get; init; } = Brushes.Black;
    }
}
