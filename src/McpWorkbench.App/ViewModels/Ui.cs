using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Windows.Media;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

/// <summary>视图模型共用的画刷与显示文案，集中定义避免散落魔法色值。</summary>
public static class Ui
{
    private static SolidColorBrush B(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    public static readonly Brush HighBg = B("#FDE7E9");
    public static readonly Brush HighFg = B("#B42318");
    public static readonly Brush MediumBg = B("#FFF1E0");
    public static readonly Brush MediumFg = B("#B54708");
    public static readonly Brush LowBg = B("#E6F4EA");
    public static readonly Brush LowFg = B("#1E7B34");
    public static readonly Brush AccentSoft = B("#E6F0FA");
    public static readonly Brush InfoBg = B("#EEF2F7");
    public static readonly Brush InfoFg = B("#42526E");
    public static readonly Brush Ok = B("#1E7B34");
    public static readonly Brush GreenFg = B("#1E7B34");
    public static readonly Brush MutedFg = B("#8A94A6");
    public static readonly Brush AccentFg = B("#0F6CBD");
    public static readonly Brush WarnFg = B("#B54708");
    public static readonly Brush ErrorFg = B("#B42318");
    public static readonly Brush TextFg = B("#1B1F24");

    public static Brush RiskBg(RiskLevel level) => level switch
    {
        RiskLevel.High => HighBg,
        RiskLevel.Medium => MediumBg,
        _ => LowBg
    };

    public static Brush RiskFg(RiskLevel level) => level switch
    {
        RiskLevel.High => HighFg,
        RiskLevel.Medium => MediumFg,
        _ => LowFg
    };

    public static Brush StatusFg(ValidationStatus? status) => status switch
    {
        ValidationStatus.Ok => Ok,
        ValidationStatus.Timeout => WarnFg,
        ValidationStatus.SpawnFailed => ErrorFg,
        ValidationStatus.HandshakeFailed => ErrorFg,
        _ => MutedFg
    };

    public static Brush LevelBg(string? level) => level switch
    {
        "warn" => MediumBg,
        "error" => HighBg,
        _ => InfoBg
    };

    public static Brush LevelFg(string? level) => level switch
    {
        "warn" => MediumFg,
        "error" => HighFg,
        _ => InfoFg
    };

    public static string LevelText(string? level) => level switch
    {
        "warn" => "警告",
        "error" => "错误",
        _ => "信息"
    };
}
