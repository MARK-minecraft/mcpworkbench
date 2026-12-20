using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using McpWorkbench.App.Services;
using McpWorkbench.Core;
using McpWorkbench.Runtime;

namespace McpWorkbench.App.ViewModels;

public sealed class FrameRow
{
    public ProtocolFrame Frame { get; }

    public FrameRow(ProtocolFrame frame) => Frame = frame;

    public string TimeText => Frame.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");

    public string DirectionText => Frame.Direction switch
    {
        ProtocolDirection.ClientToServer => "→ 客户端发送",
        ProtocolDirection.ServerToClient => "← 服务端响应",
        _ => "· 传输信息"
    };

    public Brush DirectionForeground => Frame.Direction switch
    {
        ProtocolDirection.ClientToServer => Ui.AccentFg,
        ProtocolDirection.ServerToClient => Ui.GreenFg,
        _ => Ui.MutedFg
    };

    public string Text => Frame.Text;
    public string Note => Frame.Note;
    public bool HasNote => !string.IsNullOrEmpty(Frame.Note);
    public bool IsInfo => Frame.Direction == ProtocolDirection.Info;
}

public partial class StderrRow
{
    public string Text { get; }
    public StderrRow(string text) => Text = text;
}

public partial class TestBenchViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ServerService _servers;
    private readonly SettingsService _settings;
    private readonly IAuditRepository _audit;
    private readonly IAppDialogs _dialogs;
    private readonly AppBus _bus;
    private McpClient? _client;
    private ServerDefinition? _connected;

    public ObservableCollection<ServerDefinition> Servers { get; } = new();
    public ObservableCollection<McpToolInfo> Tools { get; } = new();
    public ObservableCollection<FrameRow> Frames { get; } = new();
    public ObservableCollection<string> StderrLines { get; } = new();

    [ObservableProperty] private ServerDefinition? selectedServer;
    [ObservableProperty] private McpToolInfo? selectedTool;
    [ObservableProperty] private string argsJson = "{}";
    [ObservableProperty] private string resultText = string.Empty;
    [ObservableProperty] private string statusText = "未连接";
    [ObservableProperty] private Brush statusForeground = Ui.MutedFg;
    [ObservableProperty] private bool isConnected;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string serverInfoText = "选择一个服务后点击“连接”。";

    public TestBenchViewModel(ServerService servers, SettingsService settings, IAuditRepository audit, IAppDialogs dialogs, AppBus bus)
    {
        _servers = servers;
        _settings = settings;
        _audit = audit;
        _dialogs = dialogs;
        _bus = bus;
        bus.DataChanged += RefreshAsync;
    }

    partial void OnSelectedToolChanged(McpToolInfo? value)
    {
        if (value is not null) ArgsJson = value.BuildArgumentsTemplate();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var previouslySelected = SelectedServer?.Id;
            var list = await _servers.GetAllAsync();
            Servers.Clear();
            foreach (var server in list.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)) Servers.Add(server);
            if (previouslySelected is not null)
                SelectedServer = Servers.FirstOrDefault(s => s.Id == previouslySelected);
        }
        catch (Exception ex)
        {
            ServerInfoText = "加载服务列表失败：" + ex.Message;
        }
    }

    private void Post(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(action);
        else action();
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (SelectedServer is null)
        {
            _bus.Notify("请先在左侧选择服务", true);
            return;
        }
        await DisconnectInternalAsync();
        var server = SelectedServer.Clone();
        var settings = await _settings.LoadAsync();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 1, 300));

        IsBusy = true;
        StatusText = "正在启动并握手…";
        StatusForeground = Ui.MutedFg;
        ServerInfoText = $"{server.Name} · {server.Transport.DisplayName()}";
        Frames.Clear();
        StderrLines.Clear();
        Tools.Clear();
        ResultText = string.Empty;

        var client = McpClient.Create(server);
        client.Frame += f => Post(() =>
        {
            Frames.Add(new FrameRow(f));
            Trim(Frames, 600);
        });
        client.StderrLine += line => Post(() =>
        {
            StderrLines.Add(line);
            Trim(StderrLines, 600);
        });
        _client = client;
        _connected = server;

        try
        {
            await client.StartAsync();
            var init = await client.InitializeAsync(timeout);
            var tools = await client.ListToolsAsync(timeout);
            Tools.Clear();
            foreach (var tool in tools) Tools.Add(tool);
            SelectedTool = Tools.FirstOrDefault();
            IsConnected = true;
            StatusText = $"已连接 · {init.ServerName} {init.ServerVersion} · 协议 {init.ProtocolVersion} · {Tools.Count} 个工具";
            StatusForeground = Ui.GreenFg;
        }
        catch (Exception ex)
        {
            IsConnected = false;
            StatusText = "连接失败";
            StatusForeground = Ui.ErrorFg;
            ResultText = ex.Message + (ex.InnerException is null ? string.Empty : "\n" + ex.InnerException.Message);
            await SafeDisposeAsync(client);
            if (ReferenceEquals(_client, client)) _client = null;
            _bus.Notify("连接失败：" + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DisconnectAsync()
    {
        await DisconnectInternalAsync();
        StatusText = "已断开";
        StatusForeground = Ui.MutedFg;
        _bus.Notify("已断开测试连接");
    }

    public async Task DisconnectSilentlyAsync() => await DisconnectInternalAsync();

    private async Task DisconnectInternalAsync()
    {
        var client = _client;
        _client = null;
        _connected = null;
        IsConnected = false;
        if (client is not null) await SafeDisposeAsync(client);
    }

    private static async Task SafeDisposeAsync(McpClient client)
    {
        try { await client.DisposeAsync(); }
        catch { /* 忽略清理异常 */ }
    }

    [RelayCommand]
    private async Task CallToolAsync()
    {
        if (!IsConnected || _client is null || _connected is null)
        {
            _bus.Notify("请先连接服务", true);
            return;
        }
        if (SelectedTool is null)
        {
            _bus.Notify("请先选择要调用的工具", true);
            return;
        }

        JsonNode? args = null;
        var text = (ArgsJson ?? string.Empty).Trim();
        if (text.Length > 0)
        {
            try
            {
                args = JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                ResultText = "参数不是有效的 JSON：" + ex.Message;
                return;
            }
            if (args is not JsonObject)
            {
                ResultText = "工具参数必须是 JSON 对象（例如 {\"text\":\"hello\"}）";
                return;
            }
        }

        var settings = await _settings.LoadAsync();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 1, 300));
        var risk = RiskEngine.Assess(_connected);
        if (risk.Level == RiskLevel.High)
        {
            var confirmed = await _dialogs.ConfirmRiskAsync(new RiskConfirmationRequest
            {
                Operation = "tool",
                Verb = "调用工具",
                Target = $"{_connected.Name} / {SelectedTool.Name}",
                Message = $"服务“{_connected.Name}”被判定为高风险，即将在本机调用工具“{SelectedTool.Name}”。确认继续？",
                Servers = new[] { _connected },
                Assessments = new[] { risk }
            });
            if (!confirmed)
            {
                _bus.Notify("已取消工具调用：未确认高风险", true);
                return;
            }
            await _audit.WriteAsync(new AuditEntry
            {
                Ts = DateTimeOffset.Now,
                ServerId = _connected.Id,
                Event = AuditEvents.ToolHighRiskConfirmed,
                Level = "warn",
                DetailJson = JsonSerializer.Serialize(new
                {
                    server = _connected.Name,
                    tool = SelectedTool.Name,
                    tags = risk.Tags.Select(t => t.ToKey()).ToArray()
                }, JsonDefaults.Compact)
            });
        }

        IsBusy = true;
        ResultText = "调用中…";
        try
        {
            var result = await _client.CallToolAsync(SelectedTool.Name, args, timeout);
            ResultText = JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            _bus.Notify($"工具 {SelectedTool.Name} 调用返回");
        }
        catch (McpTimeoutException ex)
        {
            ResultText = "调用超时：" + ex.Message + "\n已自动发送 notifications/cancelled，会话仍可继续使用。";
            _bus.Notify("工具调用超时", true);
        }
        catch (McpRpcException ex)
        {
            ResultText = $"JSON-RPC 错误 {ex.Code}：{ex.Message}\n{ex.DataJson}";
            _bus.Notify($"工具调用返回错误 {ex.Code}", true);
        }
        catch (Exception ex)
        {
            ResultText = "调用失败：" + ex.Message;
            _bus.Notify("调用失败：" + ex.Message, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ClearTimeline()
    {
        Frames.Clear();
        StderrLines.Clear();
        ResultText = string.Empty;
    }

    private static void Trim<T>(ObservableCollection<T> collection, int max)
    {
        while (collection.Count > max) collection.RemoveAt(0);
    }

    public async ValueTask DisposeAsync() => await DisconnectInternalAsync();
}
