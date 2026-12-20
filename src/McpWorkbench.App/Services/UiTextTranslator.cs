using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using McpWorkbench.Core;
using Loc = McpWorkbench.Core.Localization;

namespace McpWorkbench.App.Services;

/// <summary>
/// 运行时界面翻译器：不侵入各页面/对话框/视图模型，在元素加载及其文本属性变化时，
/// 把中文基准文案经 <see cref="Loc.Translate"/> 替换为当前语言。
/// 使用 SetCurrentValue 保留原有数据绑定，不破坏 MVVM 绑定源；中文模式下不安装。
/// </summary>
public static class UiTextTranslator
{
    private static bool _installed;
    private static readonly ConditionalWeakTable<DependencyObject, HashSet<DependencyProperty>> Hooked = new();

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnLoaded));
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        HookElement(fe);
    }

    private static void HookElement(FrameworkElement fe)
    {
        if (fe is TextBlock tb)
        {
            HookProperty(tb, TextBlock.TextProperty);
            HookInlines(tb.Inlines);
        }
        if (fe is ContentControl cc) HookProperty(cc, ContentControl.ContentProperty);
        if (fe is ContentPresenter cp) HookProperty(cp, ContentPresenter.ContentProperty);
        if (fe is HeaderedContentControl hcc) HookProperty(hcc, HeaderedContentControl.HeaderProperty);
        if (fe is HeaderedItemsControl hic) HookProperty(hic, HeaderedItemsControl.HeaderProperty);
        if (fe is Window window) HookProperty(window, Window.TitleProperty);
        HookProperty(fe, FrameworkElement.ToolTipProperty);
        // WPF-UI 的 TitleBar 有自己的 Title 依赖属性（不经过 Window.Title）
        var titleField = fe.GetType().GetField("TitleProperty", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
        if (titleField?.GetValue(null) is DependencyProperty titleProperty && titleProperty.PropertyType == typeof(string))
            HookProperty(fe, titleProperty);
        if (fe is DataGrid grid)
        {
            foreach (var column in grid.Columns)
            {
                if (column.Header is string header && Loc.ContainsCjk(header))
                    column.Header = Loc.Translate(header);
            }
        }
    }

    private static void HookInlines(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run) HookProperty(run, Run.TextProperty);
            else if (inline is Span span) HookInlines(span.Inlines);
        }
    }

    private static void HookProperty(DependencyObject obj, DependencyProperty property)
    {
        if (property.PropertyType != typeof(string)) return;
        var set = Hooked.GetOrCreateValue(obj);
        if (!set.Add(property)) return;
        try
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(property, obj.GetType());
            if (descriptor is null) return;
            EventHandler handler = (_, _) => TranslateProperty(obj, property);
            descriptor.AddValueChanged(obj, handler);
        }
        catch
        {
            // 个别控件属性没有描述符时仅跳过动态监听，仍做一次当前值翻译
        }
        TranslateProperty(obj, property);
    }

    private static void TranslateProperty(DependencyObject obj, DependencyProperty property)
    {
        if (property.PropertyType != typeof(string)) return;
        if (obj.GetValue(property) is not string current || current.Length == 0) return;
        if (!Loc.ContainsCjk(current)) return;
        var translated = Loc.Translate(current);
        if (string.Equals(translated, current, StringComparison.Ordinal)) return;
        try { obj.SetCurrentValue(property, translated); }
        catch { /* 极少数只读/模板属性忽略 */ }
    }
}
