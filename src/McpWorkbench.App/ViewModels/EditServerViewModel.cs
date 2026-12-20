using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Media;
using McpWorkbench.App.Services;
using McpWorkbench.Core;

namespace McpWorkbench.App.ViewModels;

/// <summary>环境变量 / 请求头编辑行。机密值默认掩码显示，点击“修改”后才展示明文以便编辑。</summary>
public partial class EntryRow : ObservableObject
{
    private readonly string _maskStyle;

    public EntryRow(string key, string value, bool isSecret, string maskStyle)
    {
        this.key = key;
        this.value = value;
        this.isSecret = isSecret;
        _maskStyle = maskStyle;
    }

    [ObservableProperty] private string key = string.Empty;
    [ObservableProperty] private string value = string.Empty;
    [ObservableProperty] private bool isSecret;
    [ObservableProperty] private bool isRevealed;

    public bool IsMasked => IsSecret && !IsRevealed;

    public string DisplayValue
    {
        get => IsMasked ? Masking.Format(Value, _maskStyle) : Value;
        set
        {
            if (IsMasked) return;
            if (Value == value) return;
            Value = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    public string ToggleText => IsMasked ? "修改" : "隐藏";

    partial void OnKeyChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && SecretHeuristics.IsSecretKey(value) && !IsSecret)
            IsSecret = true;
    }

    partial void OnValueChanged(string value) => OnPropertyChanged(nameof(DisplayValue));

    partial void OnIsSecretChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMasked));
        OnPropertyChanged(nameof(DisplayValue));
        OnPropertyChanged(nameof(ToggleText));
    }

    partial void OnIsRevealedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMasked));
        OnPropertyChanged(nameof(DisplayValue));
        OnPropertyChanged(nameof(ToggleText));
    }

    [RelayCommand]
    private void ToggleReveal() => IsRevealed = !IsRevealed;

    public ConfigEntry ToEntry() => new(Key.Trim(), Value ?? string.Empty, IsSecret);
}

public partial class EditServerViewModel : ObservableObject
{
    private readonly ServerDefinition? _existing;
    private readonly ServerService _servers;
    private readonly AppBus _bus;
    private readonly string _maskStyle;

    public event Action<bool>? RequestClose;

    public string WindowTitle { get; }
    public ObservableCollection<EntryRow> Env { get; } = new();
    public ObservableCollection<EntryRow> Headers { get; } = new();

    [ObservableProperty] private string name = string.Empty;
    [ObservableProperty] private string description = string.Empty;
    [ObservableProperty] private bool isStdio = true;
    [ObservableProperty] private bool isSse;
    [ObservableProperty] private bool isHttp;
    [ObservableProperty] private string command = string.Empty;
    [ObservableProperty] private string argsText = string.Empty;
    [ObservableProperty] private string cwd = string.Empty;
    [ObservableProperty] private string url = string.Empty;
    [ObservableProperty] private string toolAllowText = string.Empty;
    [ObservableProperty] private string toolDenyText = string.Empty;
    [ObservableProperty] private string errorText = string.Empty;
    [ObservableProperty] private bool isSaving;
    [ObservableProperty] private string riskLevelText = "低风险";
    [ObservableProperty] private string riskScoreText = "风险评分 0";
    [ObservableProperty] private string riskTagsText = "无标签";
    [ObservableProperty] private string riskReasonsText = "未发现风险项";
    [ObservableProperty] private Brush riskBackground = Ui.LowBg;
    [ObservableProperty] private Brush riskForeground = Ui.LowFg;

    /// <summary>SSE 或 Streamable HTTP 都属于远程端点，共用 URL 与请求头编辑区。</summary>
    public bool IsRemote => !IsStdio;

    public EditServerViewModel(ServerDefinition? existing, ServerService servers, AppBus bus, string maskStyle, bool isNew = false)
    {
        _existing = isNew ? null : existing?.Clone();
        _servers = servers;
        _bus = bus;
        _maskStyle = string.IsNullOrWhiteSpace(maskStyle) ? "dots_tail" : maskStyle;
        WindowTitle = existing is null || isNew ? "新建服务" : $"编辑服务 · {existing.Name}";

        if (existing is not null)
        {
            name = existing.Name;
            description = existing.Description;
            isStdio = existing.Transport == TransportKind.Stdio;
            isSse = existing.Transport == TransportKind.Sse;
            isHttp = existing.Transport == TransportKind.StreamableHttp;
            command = existing.Command;
            argsText = string.Join("\n", existing.Args);
            cwd = existing.Cwd;
            url = existing.Url;
            toolAllowText = string.Join("\n", existing.ToolAllowList);
            toolDenyText = string.Join("\n", existing.ToolDenyList);
            foreach (var entry in existing.Env) Env.Add(CreateRow(entry));
            foreach (var entry in existing.Headers) Headers.Add(CreateRow(entry));
        }

        Env.CollectionChanged += OnEntriesChanged;
        Headers.CollectionChanged += OnEntriesChanged;
        foreach (var row in Env.Concat(Headers)) row.PropertyChanged += OnEntryPropertyChanged;
        RefreshRisk();
    }

    private EntryRow CreateRow(ConfigEntry entry) => new(entry.Key, entry.Value, entry.IsSecret, _maskStyle);

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (EntryRow row in e.NewItems) row.PropertyChanged += OnEntryPropertyChanged;
        if (e.OldItems is not null)
            foreach (EntryRow row in e.OldItems) row.PropertyChanged -= OnEntryPropertyChanged;
        RefreshRisk();
    }

    private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EntryRow.DisplayValue) || e.PropertyName == nameof(EntryRow.Value) ||
            e.PropertyName == nameof(EntryRow.IsSecret) || e.PropertyName == nameof(EntryRow.Key))
            RefreshRisk();
    }

    partial void OnIsStdioChanged(bool value)
    {
        if (value)
        {
            if (isSse) isSse = false;
            if (isHttp) isHttp = false;
        }
        OnPropertyChanged(nameof(IsRemote));
        RefreshRisk();
    }

    partial void OnIsSseChanged(bool value)
    {
        if (value)
        {
            if (isStdio) isStdio = false;
            if (isHttp) isHttp = false;
        }
        OnPropertyChanged(nameof(IsRemote));
        RefreshRisk();
    }

    partial void OnIsHttpChanged(bool value)
    {
        if (value)
        {
            if (isStdio) isStdio = false;
            if (isSse) isSse = false;
        }
        OnPropertyChanged(nameof(IsRemote));
        RefreshRisk();
    }
    partial void OnNameChanged(string value) => RefreshRisk();
    partial void OnDescriptionChanged(string value) => RefreshRisk();
    partial void OnCommandChanged(string value) => RefreshRisk();
    partial void OnArgsTextChanged(string value) => RefreshRisk();
    partial void OnCwdChanged(string value) => RefreshRisk();
    partial void OnUrlChanged(string value) => RefreshRisk();

    [RelayCommand]
    private void AddEnv() => Env.Add(CreateRow(new ConfigEntry(string.Empty, string.Empty)));

    [RelayCommand]
    private void RemoveEnv(EntryRow? row)
    {
        if (row is not null) Env.Remove(row);
    }

    [RelayCommand]
    private void AddHeader() => Headers.Add(CreateRow(new ConfigEntry(string.Empty, string.Empty)));

    [RelayCommand]
    private void RemoveHeader(EntryRow? row)
    {
        if (row is not null) Headers.Remove(row);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsSaving) return;
        ErrorText = string.Empty;
        IsSaving = true;
        try
        {
            var saved = await _servers.SaveAsync(BuildModel());
            _bus.Notify($"已保存服务“{saved.Name}”");
            await _bus.NotifyDataChangedAsync();
            RequestClose?.Invoke(true);
        }
        catch (RiskConfirmationDeniedException)
        {
            ErrorText = "未确认高风险：服务未保存为启用状态。";
        }
        catch (WorkbenchValidationException ex)
        {
            ErrorText = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorText = "保存失败：" + ex.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);

    private static List<string> SplitLines(string? text) =>
        (text ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

    private ServerDefinition BuildModel()
    {
        var model = _existing?.Clone() ?? new ServerDefinition();
        model.Name = (Name ?? string.Empty).Trim();
        model.Description = (Description ?? string.Empty).Trim();
        model.Transport = IsStdio ? TransportKind.Stdio : IsSse ? TransportKind.Sse : TransportKind.StreamableHttp;
        model.Command = (Command ?? string.Empty).Trim();
        model.Args = SplitLines(ArgsText);
        model.Cwd = (Cwd ?? string.Empty).Trim();
        model.Url = (Url ?? string.Empty).Trim();
        model.Env = Env.Where(e => !string.IsNullOrWhiteSpace(e.Key)).Select(e => e.ToEntry()).ToList();
        model.Headers = Headers.Where(e => !string.IsNullOrWhiteSpace(e.Key)).Select(e => e.ToEntry()).ToList();
        model.ToolAllowList = SplitLines(ToolAllowText);
        model.ToolDenyList = SplitLines(ToolDenyText);
        model.Normalize();
        model.RiskTags = RiskEngine.Assess(model).Tags.ToList();
        return model;
    }

    private void RefreshRisk()
    {
        var risk = RiskEngine.Assess(BuildModel());
        RiskLevelText = RiskEngine.DisplayName(risk.Level);
        RiskScoreText = $"风险评分 {risk.Score}";
        RiskTagsText = risk.Tags.Count == 0 ? "无标签" : string.Join(" · ", risk.Tags.Select(t => t.DisplayName()));
        RiskReasonsText = risk.Reasons.Count == 0 ? "未发现风险项" : string.Join("\n", risk.Reasons.Select(r => "• " + r));
        RiskBackground = Ui.RiskBg(risk.Level);
        RiskForeground = Ui.RiskFg(risk.Level);
    }
}
