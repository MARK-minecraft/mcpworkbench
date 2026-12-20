using System.Collections.Concurrent;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Loc = McpWorkbench.Core.Localization;

namespace McpWorkbench.App.Services;

/// <summary>
/// 运行时界面翻译器：不侵入各页面/对话框/视图模型，在英文模式下周期性扫描已打开窗口的可视树与弹出层，
/// 把中文基准文案经 <see cref="Loc.Translate"/> 替换为当前语言。
/// 使用 SetCurrentValue 保留原有数据绑定，不破坏 MVVM 绑定源；中文模式下不安装。
/// 采用定时重扫而非 Loaded 路由事件：绑定值、虚拟化列表行与后打开的对话框都能被覆盖。
/// </summary>
public static class UiTextTranslator
{
    private static bool _installed;
    private static DispatcherTimer? _timer;
    private static readonly ConcurrentDictionary<Type, DependencyProperty?> TitlePropertyCache = new();

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _timer.Tick += (_, _) => TranslateAll();
        _timer.Start();
        Application.Current?.Dispatcher.BeginInvoke(TranslateAll, DispatcherPriority.Loaded);
    }

    /// <summary>立即扫描全部窗口并翻译当前显示的中文文案（供安装后首帧与定时器调用）。</summary>
    public static void TranslateAll()
    {
        if (!Loc.IsEnglish || Application.Current is null) return;
        try
        {
            foreach (Window window in Application.Current.Windows)
            {
                if (window is null) continue;
                TranslateElement(window);
                Walk(window, 0);
            }
        }
        catch
        {
            // 单个窗口扫描失败不影响其余窗口
        }
    }

    private static void Walk(DependencyObject node, int depth)
    {
        if (depth > 200) return;
        int count;
        try { count = VisualTreeHelper.GetChildrenCount(node); }
        catch { return; }
        for (var i = 0; i < count; i++)
        {
            DependencyObject child;
            try { child = VisualTreeHelper.GetChild(node, i); }
            catch { continue; }
            if (child is null) continue;
            TranslateElement(child);
            if (child is Popup popup && popup.Child is not null)
            {
                TranslateElement(popup.Child);
                Walk(popup.Child, depth + 1);
            }
            Walk(child, depth + 1);
        }
    }

    private static void TranslateElement(DependencyObject element)
    {
        if (element is TextBlock textBlock)
        {
            TranslateProperty(textBlock, TextBlock.TextProperty);
            TranslateInlines(textBlock.Inlines);
        }
        if (element is Run run) TranslateProperty(run, Run.TextProperty);
        if (element is ContentControl contentControl) TranslateProperty(contentControl, ContentControl.ContentProperty);
        if (element is ContentPresenter contentPresenter) TranslateProperty(contentPresenter, ContentPresenter.ContentProperty);
        if (element is HeaderedContentControl headeredContent) TranslateProperty(headeredContent, HeaderedContentControl.HeaderProperty);
        if (element is HeaderedItemsControl headeredItems) TranslateProperty(headeredItems, HeaderedItemsControl.HeaderProperty);
        if (element is Window window) TranslateProperty(window, Window.TitleProperty);
        if (element is FrameworkElement framework) TranslateProperty(framework, FrameworkElement.ToolTipProperty);

        // WPF-UI 的 TitleBar 等控件自带 Title 依赖属性（不经过 Window.Title）
        var titleProperty = TitlePropertyCache.GetOrAdd(element.GetType(), static type =>
        {
            var field = type.GetField("TitleProperty", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            if (field?.GetValue(null) is DependencyProperty dp && dp.PropertyType == typeof(string)
                && !ReferenceEquals(dp, Window.TitleProperty) && !ReferenceEquals(dp, FrameworkElement.ToolTipProperty))
                return dp;
            return null;
        });
        if (titleProperty is not null) TranslateProperty(element, titleProperty);

        if (element is DataGrid grid)
        {
            foreach (var column in grid.Columns)
            {
                if (column.Header is string header && Loc.ContainsCjk(header))
                {
                    try { column.Header = Loc.Translate(header); } catch { /* 忽略只读列头 */ }
                }
            }
        }
    }

    private static void TranslateInlines(InlineCollection inlines)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run) TranslateProperty(run, Run.TextProperty);
            else if (inline is Span span) TranslateInlines(span.Inlines);
        }
    }

    private static void TranslateProperty(DependencyObject obj, DependencyProperty property)
    {
        if (property.PropertyType != typeof(string)) return;
        string? current;
        try { current = obj.GetValue(property) as string; }
        catch { return; }
        if (string.IsNullOrEmpty(current) || !Loc.ContainsCjk(current)) return;
        var translated = Loc.Translate(current);
        if (string.Equals(translated, current, StringComparison.Ordinal)) return;
        try { obj.SetCurrentValue(property, translated); }
        catch { /* 极少数只读/模板属性忽略 */ }
    }
}
