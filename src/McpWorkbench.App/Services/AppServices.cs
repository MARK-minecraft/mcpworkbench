using System.Windows;
using McpWorkbench.App.Dialogs;
using McpWorkbench.App.ViewModels;
using McpWorkbench.Core;

namespace McpWorkbench.App.Services;

/// <summary>页面间轻量消息总线：数据变化后通知各页刷新，统一弹 Toast。</summary>
public sealed class AppBus
{
    public event Func<Task>? DataChanged;
    public event Action<string, bool>? Toast;

    public async Task NotifyDataChangedAsync()
    {
        var handlers = DataChanged;
        if (handlers is null) return;
        foreach (Func<Task> handler in handlers.GetInvocationList())
        {
            try { await handler(); }
            catch { /* 单个页面刷新失败不影响其它页面 */ }
        }
    }

    public void Notify(string message, bool isError = false) => Toast?.Invoke(message, isError);
}

public interface IAppDialogs
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定");
    Task ShowMessageAsync(string title, string message);
    Task<bool> ConfirmRiskAsync(RiskConfirmationRequest request);
    Task<bool> ShowEditServerAsync(EditServerViewModel vm);
    Task<bool> ShowImportAsync(ImportWizardViewModel vm);
    Task<ExportTarget?> ShowExportTargetEditorAsync(ExportTarget? existing);
    Task<ServerTemplate?> ShowTemplatePickerAsync();
    Task<ServerDefinition?> ShowQuickAddAsync();
}

/// <summary>IRiskConfirmation 的 WPF 实现：切回 UI 线程弹出高风险确认窗，供领域服务直接 await。</summary>
public sealed class WpfRiskConfirmation : IRiskConfirmation
{
    private readonly IAppDialogs _dialogs;

    public WpfRiskConfirmation(IAppDialogs dialogs) => _dialogs = dialogs;

    public Task<bool> ConfirmAsync(RiskConfirmationRequest request, CancellationToken ct = default)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) return _dialogs.ConfirmRiskAsync(request);
        return dispatcher.InvokeAsync(() => _dialogs.ConfirmRiskAsync(request)).Task.Unwrap();
    }
}

public sealed class WpfDialogService : IAppDialogs
{
    private static Window? Owner => Application.Current?.MainWindow is { IsLoaded: true } w ? w : null;

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "确定")
    {
        var window = new ConfirmWindow(title, message, confirmText, showCancel: true) { Owner = Owner };
        return Task.FromResult(window.ShowDialog() == true);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        var window = new ConfirmWindow(title, message, "知道了", showCancel: false) { Owner = Owner };
        window.ShowDialog();
        return Task.CompletedTask;
    }

    public Task<bool> ConfirmRiskAsync(RiskConfirmationRequest request)
    {
        var window = new RiskConfirmWindow(request) { Owner = Owner };
        return Task.FromResult(window.ShowDialog() == true);
    }

    public Task<bool> ShowEditServerAsync(EditServerViewModel vm)
    {
        var window = new EditServerWindow(vm) { Owner = Owner };
        vm.RequestClose += result => { try { window.DialogResult = result; } catch (InvalidOperationException) { window.Close(); } };
        return Task.FromResult(window.ShowDialog() == true);
    }

    public Task<bool> ShowImportAsync(ImportWizardViewModel vm)
    {
        var window = new ImportWindow(vm) { Owner = Owner };
        vm.RequestClose += result => { try { window.DialogResult = result; } catch (InvalidOperationException) { window.Close(); } };
        return Task.FromResult(window.ShowDialog() == true);
    }

    public Task<ExportTarget?> ShowExportTargetEditorAsync(ExportTarget? existing)
    {
        var vm = new ExportTargetEditViewModel(existing);
        var window = new ExportTargetWindow(vm) { Owner = Owner };
        var ok = window.ShowDialog() == true;
        return Task.FromResult(ok ? vm.Result : null);
    }

    public Task<ServerTemplate?> ShowTemplatePickerAsync()
    {
        var vm = new TemplatePickerViewModel();
        var window = new TemplatePickerWindow(vm) { Owner = Owner };
        vm.RequestClose += result => { try { window.DialogResult = result; } catch (InvalidOperationException) { window.Close(); } };
        var ok = window.ShowDialog() == true;
        return Task.FromResult(ok ? vm.SelectedTemplate : null);
    }

    public Task<ServerDefinition?> ShowQuickAddAsync()
    {
        var vm = new QuickAddViewModel();
        var window = new QuickAddWindow(vm) { Owner = Owner };
        vm.RequestClose += result => { try { window.DialogResult = result; } catch (InvalidOperationException) { window.Close(); } };
        var ok = window.ShowDialog() == true;
        return Task.FromResult(ok ? vm.Result : null);
    }
}
