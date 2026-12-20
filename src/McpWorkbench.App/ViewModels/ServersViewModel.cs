using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public partial class ServersViewModel : ObservableObject
{
    private readonly ServerService _servers;
    private readonly IWorkbenchRepository _repo;
    private readonly ValidationService _validation;
    private readonly SettingsService _settings;
    private readonly ImportService _import;
    private readonly IAppDialogs _dialogs;
    private readonly AppBus _bus;

    public ObservableCollection<ServerRow> All { get; } = new();
    public ObservableCollection<ServerRow> Visible { get; } = new();
    public IReadOnlyList<string> RiskFilters { get; } = new[] { "全部", "高风险", "中风险", "低风险" };

    [ObservableProperty] private string filterText = string.Empty;
    [ObservableProperty] private string filterRisk = "全部";
    [ObservableProperty] private string statusText = "加载中…";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string busyText = string.Empty;

    public ServersViewModel(
        ServerService servers,
        IWorkbenchRepository repo,
        ValidationService validation,
        SettingsService settings,
        ImportService import,
        IAppDialogs dialogs,
        AppBus bus)
    {
        _servers = servers;
        _repo = repo;
        _validation = validation;
        _settings = settings;
        _import = import;
        _dialogs = dialogs;
        _bus = bus;
        bus.DataChanged += RefreshAsync;
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnFilterRiskChanged(string value) => ApplyFilter();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var servers = await _servers.GetAllAsync();
            IReadOnlyList<ValidationItem> latest = Array.Empty<ValidationItem>();
            try { latest = await _repo.GetLatestValidationItemsAsync(); }
            catch { /* 校验结果读取失败不影响列表 */ }
            var map = latest
                .GroupBy(i => i.ServerId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CompletedAt).First());

            var previouslySelected = All.Where(r => r.IsSelected).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            All.Clear();
            foreach (var server in servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                var row = new ServerRow(server, map.GetValueOrDefault(server.Id)) { IsSelected = previouslySelected.Contains(server.Id) };
                All.Add(row);
            }
            ApplyFilter();
            StatusText = $"共 {servers.Count} 个服务，已启用 {servers.Count(s => s.Enabled)} 个，列表中显示 {Visible.Count} 个";
        }
        catch (Exception ex)
        {
            StatusText = "加载失败：" + ex.Message;
        }
    }

    private void ApplyFilter()
    {
        var text = (FilterText ?? string.Empty).Trim();
        var risk = FilterRisk ?? "全部";
        var expectedLevel = risk switch
        {
            "高风险" => RiskLevel.High,
            "中风险" => RiskLevel.Medium,
            "低风险" => RiskLevel.Low,
            _ => (RiskLevel?)null
        };

        var filtered = All.Where(row =>
        {
            if (expectedLevel is not null && row.RiskLevel != expectedLevel.Value) return false;
            if (text.Length == 0) return true;
            return row.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || row.Description.Contains(text, StringComparison.OrdinalIgnoreCase)
                   || row.Summary.Contains(text, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        Visible.Clear();
        foreach (var row in filtered) Visible.Add(row);
        if (All.Count > 0) StatusText = $"共 {All.Count} 个服务，已启用 {All.Count(s => s.Enabled)} 个，列表中显示 {Visible.Count} 个";
    }

    [RelayCommand]
    private async Task NewServerAsync()
    {
        var vm = new EditServerViewModel(null, _servers, _bus, (await _settings.LoadAsync()).MaskStyle);
        await _dialogs.ShowEditServerAsync(vm);
    }

    [RelayCommand]
    private async Task NewFromTemplateAsync()
    {
        var template = await _dialogs.ShowTemplatePickerAsync();
        if (template is null) return;
        var mask = (await _settings.LoadAsync()).MaskStyle;
        var vm = new EditServerViewModel(template.CreateServer(), _servers, _bus, mask, isNew: true);
        await _dialogs.ShowEditServerAsync(vm);
    }

    [RelayCommand]
    private async Task QuickAddAsync()
    {
        var draft = await _dialogs.ShowQuickAddAsync();
        if (draft is null) return;
        var mask = (await _settings.LoadAsync()).MaskStyle;
        var vm = new EditServerViewModel(draft, _servers, _bus, mask, isNew: true);
        await _dialogs.ShowEditServerAsync(vm);
    }

    [RelayCommand]
    private async Task EditAsync(ServerRow? row)
    {
        if (row is null) return;
        var fresh = await _servers.GetAsync(row.Id);
        if (fresh is null)
        {
            _bus.Notify("服务不存在，可能已被删除", true);
            await RefreshAsync();
            return;
        }
        var vm = new EditServerViewModel(fresh, _servers, _bus, (await _settings.LoadAsync()).MaskStyle);
        await _dialogs.ShowEditServerAsync(vm);
    }

    [RelayCommand]
    private async Task DeleteAsync(ServerRow? row)
    {
        if (row is null) return;
        var ok = await _dialogs.ConfirmAsync("删除服务", $"将删除服务“{row.Name}”。\n删除前会自动创建快照，可在快照中心恢复。", "删除");
        if (!ok) return;
        try
        {
            var snapshot = await _servers.DeleteAsync(row.Id);
            _bus.Notify($"已删除“{row.Name}”，删除前快照 #{snapshot?.Id}");
            await _bus.NotifyDataChangedAsync();
        }
        catch (Exception ex)
        {
            _bus.Notify("删除失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync(ServerRow? row)
    {
        if (row is null) return;
        var target = !row.Enabled;
        try
        {
            await _servers.SetEnabledAsync(row.Id, target);
            _bus.Notify(target ? $"已启用“{row.Name}”" : $"已停用“{row.Name}”");
            await _bus.NotifyDataChangedAsync();
        }
        catch (RiskConfirmationDeniedException)
        {
            _bus.Notify("未确认高风险，服务保持停用", true);
        }
        catch (Exception ex)
        {
            _bus.Notify("操作失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task BatchDeleteAsync()
    {
        var selected = All.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            _bus.Notify("请先勾选要删除的服务", true);
            return;
        }
        var ok = await _dialogs.ConfirmAsync("批量删除", $"将删除选中的 {selected.Count} 个服务。\n删除前会自动创建快照，可在快照中心恢复。", "删除");
        if (!ok) return;
        try
        {
            var snapshot = await _servers.DeleteManyAsync(selected.Select(r => r.Id).ToList());
            _bus.Notify($"已批量删除 {selected.Count} 个服务，快照 #{snapshot?.Id}");
            await _bus.NotifyDataChangedAsync();
        }
        catch (Exception ex)
        {
            _bus.Notify("批量删除失败：" + ex.Message, true);
        }
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var row in All) row.IsSelected = false;
    }

    [RelayCommand]
    private async Task BatchValidateAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        BusyText = "正在批量校验（4 路并发）…";
        StatusText = BusyText;
        try
        {
            var settings = await _settings.LoadAsync();
            var progress = new Progress<ValidationItem>(item =>
            {
                var row = All.FirstOrDefault(r => r.Id == item.ServerId);
                row?.ApplyValidation(item);
                StatusText = $"已校验 {item.ServerName}：{item.Status.DisplayName()}";
            });
            var outcome = await _validation.RunAsync(settings.ValidationTimeoutSeconds, ValidationService.DefaultConcurrency, progress);
            _bus.Notify($"批量校验完成：{outcome.Run.OkCount}/{outcome.Run.Total} 正常，耗时 {outcome.Run.DurationMs} ms");
            await RefreshAsync();
            StatusText = $"上次校验：{outcome.Run.OkCount}/{outcome.Run.Total} 正常 · 耗时 {outcome.Run.DurationMs} ms";
            await _bus.NotifyDataChangedAsync();
        }
        catch (Exception ex)
        {
            _bus.Notify("批量校验失败：" + ex.Message, true);
            StatusText = "批量校验失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var vm = new ImportWizardViewModel(_import, _dialogs, _bus);
        await _dialogs.ShowImportAsync(vm);
    }
}
