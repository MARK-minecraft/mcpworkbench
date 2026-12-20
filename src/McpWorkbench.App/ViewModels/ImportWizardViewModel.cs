using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Media;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

public sealed class ScanRow
{
    public HostConfigFile File { get; }

    public ScanRow(HostConfigFile file) => File = file;

    public string HostText => File.Host.DisplayName();
    public string ScopeText => File.Scope == "workspace" ? "工作区" : "用户";
    public string StatusText => !File.Exists
        ? "未发现配置文件"
        : string.IsNullOrEmpty(File.Error) ? $"已发现 · {File.ServerCount} 个服务" : $"已发现 · {File.ServerCount} 个服务（{File.Error}）";
    public string PathText => File.Path;
    public Brush StatusForeground => File.Exists ? Ui.GreenFg : Ui.MutedFg;
    public bool CanLoad => File.Exists;
}

public sealed record ConflictOption(ConflictAction Value, string Label);

public partial class ImportPlanRow : ObservableObject
{
    public ImportPlanItem Model { get; }
    public IReadOnlyList<ConflictOption> Options { get; } = new[]
    {
        new ConflictOption(ConflictAction.Overwrite, "覆盖已有"),
        new ConflictOption(ConflictAction.Skip, "跳过"),
        new ConflictOption(ConflictAction.Rename, "改名导入")
    };

    [ObservableProperty] private ConflictOption selectedOption;
    [ObservableProperty] private string renameSuggestion;

    public ImportPlanRow(ImportPlanItem model)
    {
        Model = model;
        selectedOption = Options.First(o => o.Value == model.Action);
        renameSuggestion = model.RenameSuggestion;
        Model.RenameSuggestion = renameSuggestion;
    }

    partial void OnSelectedOptionChanged(ConflictOption value)
    {
        if (value is null) return;
        Model.Action = value.Value;
        OnPropertyChanged(nameof(CanRename));
        OnPropertyChanged(nameof(ActionHint));
    }

    partial void OnRenameSuggestionChanged(string value)
    {
        Model.RenameSuggestion = value ?? string.Empty;
        Model.FinalName = string.IsNullOrWhiteSpace(value) ? Model.OriginalName : value.Trim();
    }

    public string Name => Model.OriginalName;
    public string DraftSummary => Model.Draft.Transport != TransportKind.Stdio
        ? Model.Draft.Transport.DisplayName() + " · " + Model.Draft.Url
        : "stdio · " + (Model.Draft.Args.Count == 0 ? Model.Draft.Command : Model.Draft.Command + " " + string.Join(" ", Model.Draft.Args));
    public bool IsConflict => Model.Conflict;
    public string ConflictText => Model.Conflict ? "与已有服务同名" : "新服务";
    public Brush ConflictForeground => Model.Conflict ? Ui.MediumFg : Ui.GreenFg;
    public Brush ConflictBackground => Model.Conflict ? Ui.MediumBg : Ui.LowBg;
    public bool CanRename => SelectedOption.Value == ConflictAction.Rename;
    public string ActionHint => SelectedOption.Value switch
    {
        ConflictAction.Overwrite => IsConflict ? "用导入的配置替换已有同名服务，保留其 Id 与策略名单" : "直接创建新服务",
        ConflictAction.Skip => "忽略这一条，不写入",
        ConflictAction.Rename => "以新名称创建服务，不影响已有同名服务",
        _ => string.Empty
    };

    public string RiskText
    {
        get
        {
            var risk = Model.Risk;
            return $"{RiskEngine.DisplayName(risk.Level)} · {(risk.Tags.Count == 0 ? "无标签" : string.Join(" / ", risk.Tags.Select(t => t.DisplayName())))}";
        }
    }

    public Brush RiskBackground => Ui.RiskBg(Model.Risk.Level);
    public Brush RiskForeground => Ui.RiskFg(Model.Risk.Level);
}

public partial class ImportWizardViewModel : ObservableObject
{
    private readonly ImportService _import;
    private readonly IAppDialogs _dialogs;
    private readonly AppBus _bus;

    public event Action<bool>? RequestClose;

    public ObservableCollection<ScanRow> Scans { get; } = new();
    public ObservableCollection<ImportPlanRow> PlanRows { get; } = new();

    [ObservableProperty] private int step;
    [ObservableProperty] private string pasteJson = string.Empty;
    [ObservableProperty] private string errorText = string.Empty;
    [ObservableProperty] private string warningsText = string.Empty;
    [ObservableProperty] private string loadedFromText = "尚未载入文件，可直接在下方粘贴 JSON";
    [ObservableProperty] private string planSummary = string.Empty;
    [ObservableProperty] private string resultSummary = string.Empty;
    [ObservableProperty] private bool isBusy;

    public bool IsSourceStep => Step == 0;
    public bool IsPlanStep => Step == 1;
    public bool IsResultStep => Step == 2;

    public ImportWizardViewModel(ImportService import, IAppDialogs dialogs, AppBus bus)
    {
        _import = import;
        _dialogs = dialogs;
        _bus = bus;
        foreach (var file in HostPathScanner.Discover())
            Scans.Add(new ScanRow(file));
    }

    partial void OnStepChanged(int value)
    {
        OnPropertyChanged(nameof(IsSourceStep));
        OnPropertyChanged(nameof(IsPlanStep));
        OnPropertyChanged(nameof(IsResultStep));
    }

    [RelayCommand]
    private async Task LoadScanAsync(ScanRow? row)
    {
        if (row is null || !row.File.Exists) return;
        try
        {
            PasteJson = await File.ReadAllTextAsync(row.File.Path, Encoding.UTF8);
            LoadedFromText = $"已载入：{row.HostText}（{row.ScopeText}） · {row.File.Path}";
            ErrorText = string.Empty;
            WarningsText = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText = "读取配置文件失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ParseAndPlanAsync()
    {
        ErrorText = string.Empty;
        WarningsText = string.Empty;
        if (string.IsNullOrWhiteSpace(PasteJson))
        {
            ErrorText = "请先在左侧选择一份扫描到的配置，或直接粘贴宿主配置 JSON。";
            return;
        }

        var parsed = ImportParser.Parse(PasteJson);
        if (parsed.Errors.Count > 0 && parsed.Servers.Count == 0)
        {
            ErrorText = string.Join("\n", parsed.Errors);
            return;
        }

        try
        {
            var plan = await _import.BuildPlanAsync(parsed.Servers);
            PlanRows.Clear();
            foreach (var item in plan) PlanRows.Add(new ImportPlanRow(item));
            var conflicts = plan.Count(p => p.Conflict);
            PlanSummary = $"识别为 {parsed.Format} schema，共 {plan.Count} 个服务，其中 {conflicts} 个与已有服务同名。请逐项确认处理方式：";
            WarningsText = parsed.Errors.Concat(parsed.Warnings).Distinct().Aggregate(string.Empty, (acc, line) => acc + (acc.Length == 0 ? "" : "\n") + "• " + line);
            Step = 1;
        }
        catch (Exception ex)
        {
            ErrorText = "生成导入计划失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void BackToSource()
    {
        ErrorText = string.Empty;
        Step = 0;
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (IsBusy) return;
        ErrorText = string.Empty;
        IsBusy = true;
        try
        {
            var result = await _import.ApplyAsync(PlanRows.Select(r => r.Model).ToList());
            var names = result.Names.Count == 0 ? "（没有写入任何服务）" : string.Join("、", result.Names);
            ResultSummary = $"导入完成\n\n写入服务：{result.Imported} 个\n覆盖已有：{result.Overwritten} 个\n改名导入：{result.Renamed} 个\n跳过：{result.Skipped} 个\n导入前自动快照：#{result.Snapshot?.Id}\n\n服务名称：{names}";
            Step = 2;
            _bus.Notify($"导入完成：写入 {result.Imported} 个服务，快照 #{result.Snapshot?.Id}");
            await _bus.NotifyDataChangedAsync();
        }
        catch (Exception ex)
        {
            ErrorText = "导入失败，未写入任何数据：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Finish() => RequestClose?.Invoke(true);
}
