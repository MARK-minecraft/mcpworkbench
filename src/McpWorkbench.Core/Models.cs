using System.Text.Json.Serialization;

namespace McpWorkbench.Core;

public enum TransportKind
{
    Stdio,
    Sse,
    StreamableHttp
}

public enum RiskTag
{
    FileAccess,
    LocalCommand,
    NetworkAccess,
    SecretEnv
}

public enum RiskLevel
{
    Low,
    Medium,
    High
}

public enum ValidationStatus
{
    Ok,
    SpawnFailed,
    HandshakeFailed,
    Timeout
}

public enum HostType
{
    ClaudeDesktop,
    Cursor,
    VSCode,
    Windsurf
}

public enum ExportMode
{
    Compat,
    Managed
}

public static class EnumKeys
{
    public static string ToKey(this TransportKind transport) => transport switch
    {
        TransportKind.Stdio => "stdio",
        TransportKind.Sse => "sse",
        TransportKind.StreamableHttp => "streamable-http",
        _ => "stdio"
    };

    public static TransportKind ParseTransport(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "sse" => TransportKind.Sse,
        "streamable-http" or "streamable_http" or "streamablehttp" or "http" or "https" => TransportKind.StreamableHttp,
        _ => TransportKind.Stdio
    };

    public static string DisplayName(this TransportKind transport) => transport switch
    {
        TransportKind.Stdio => "stdio",
        TransportKind.Sse => "SSE",
        TransportKind.StreamableHttp => "Streamable HTTP",
        _ => transport.ToString()
    };

    public static string ToKey(this RiskTag tag) => tag switch
    {
        RiskTag.FileAccess => "file_access",
        RiskTag.LocalCommand => "local_command",
        RiskTag.NetworkAccess => "network_access",
        RiskTag.SecretEnv => "secret_env",
        _ => "file_access"
    };

    public static RiskTag ParseRiskTag(string value) => value.Trim().ToLowerInvariant() switch
    {
        "file_access" => RiskTag.FileAccess,
        "local_command" => RiskTag.LocalCommand,
        "network_access" => RiskTag.NetworkAccess,
        "secret_env" => RiskTag.SecretEnv,
        _ => RiskTag.LocalCommand
    };

    public static string DisplayName(this RiskTag tag) => tag switch
    {
        RiskTag.FileAccess => "文件访问",
        RiskTag.LocalCommand => "本地命令",
        RiskTag.NetworkAccess => "网络访问",
        RiskTag.SecretEnv => "机密环境变量",
        _ => tag.ToString()
    };

    public static string Key(this RiskTag tag) => tag.ToKey();

    public static string ToKey(this HostType host) => host switch
    {
        HostType.ClaudeDesktop => "claude",
        HostType.Cursor => "cursor",
        HostType.VSCode => "vscode",
        HostType.Windsurf => "windsurf",
        _ => "claude"
    };

    public static HostType ParseHost(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "cursor" => HostType.Cursor,
        "vscode" or "vs-code" or "code" => HostType.VSCode,
        "windsurf" => HostType.Windsurf,
        _ => HostType.ClaudeDesktop
    };

    public static string DisplayName(this HostType host) => host switch
    {
        HostType.ClaudeDesktop => "Claude Desktop",
        HostType.Cursor => "Cursor",
        HostType.VSCode => "VS Code",
        HostType.Windsurf => "Windsurf",
        _ => host.ToString()
    };

    public static string ToKey(this ValidationStatus status) => status switch
    {
        ValidationStatus.Ok => "ok",
        ValidationStatus.SpawnFailed => "spawn_failed",
        ValidationStatus.HandshakeFailed => "handshake_failed",
        ValidationStatus.Timeout => "timeout",
        _ => "handshake_failed"
    };

    public static ValidationStatus ParseValidationStatus(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "ok" => ValidationStatus.Ok,
        "spawn_failed" => ValidationStatus.SpawnFailed,
        "timeout" => ValidationStatus.Timeout,
        _ => ValidationStatus.HandshakeFailed
    };

    public static string DisplayName(this ValidationStatus status) => status switch
    {
        ValidationStatus.Ok => "正常",
        ValidationStatus.SpawnFailed => "启动失败",
        ValidationStatus.HandshakeFailed => "握手失败",
        ValidationStatus.Timeout => "超时",
        _ => status.ToString()
    };

    public static string ToKey(this ExportMode mode) => mode == ExportMode.Managed ? "managed" : "compat";
}

/// <summary>一条环境变量或 HTTP 头。Value 在内存中为明文，落库前由机密保护器加密。</summary>
public sealed class ConfigEntry
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public bool IsSecret { get; set; }

    public ConfigEntry()
    {
    }

    public ConfigEntry(string key, string value, bool isSecret = false)
    {
        Key = key;
        Value = value;
        IsSecret = isSecret;
    }

    public ConfigEntry Clone() => new(Key, Value, IsSecret);
}

public sealed class ServerDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public TransportKind Transport { get; set; } = TransportKind.Stdio;
    public string Command { get; set; } = string.Empty;
    public List<string> Args { get; set; } = new();
    public string Cwd { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public List<ConfigEntry> Env { get; set; } = new();
    public List<ConfigEntry> Headers { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public List<RiskTag> RiskTags { get; set; } = new();
    public List<string> ToolAllowList { get; set; } = new();
    public List<string> ToolDenyList { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore]
    public RiskAssessment Risk => RiskEngine.Assess(this);

    [JsonIgnore]
    public bool IsRemote => Transport != TransportKind.Stdio;

    [JsonIgnore]
    public string TransportLabel => Transport.DisplayName();

    [JsonIgnore]
    public string Summary => Transport != TransportKind.Stdio
        ? Url
        : (Args.Count == 0 ? Command : Command + " " + string.Join(" ", Args));

    public ServerDefinition Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        Transport = Transport,
        Command = Command,
        Args = new List<string>(Args),
        Cwd = Cwd,
        Url = Url,
        Env = Env.Select(e => e.Clone()).ToList(),
        Headers = Headers.Select(h => h.Clone()).ToList(),
        Enabled = Enabled,
        RiskTags = new List<RiskTag>(RiskTags),
        ToolAllowList = new List<string>(ToolAllowList),
        ToolDenyList = new List<string>(ToolDenyList),
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt
    };

    public void Normalize()
    {
        Name = (Name ?? string.Empty).Trim();
        Description = (Description ?? string.Empty).Trim();
        Command = (Command ?? string.Empty).Trim();
        Cwd = (Cwd ?? string.Empty).Trim();
        Url = (Url ?? string.Empty).Trim();
        Args = (Args ?? new List<string>()).Select(a => a ?? string.Empty).Where(a => a.Length > 0).ToList();
        Env = NormalizeEntries(Env);
        Headers = NormalizeEntries(Headers);
        ToolAllowList = NormalizeNames(ToolAllowList);
        ToolDenyList = NormalizeNames(ToolDenyList);
        if (Transport != TransportKind.Stdio)
        {
            Command = string.Empty;
            Args.Clear();
            Cwd = string.Empty;
            Env.Clear();
        }
        else
        {
            Url = string.Empty;
            Headers.Clear();
        }
    }

    private static List<ConfigEntry> NormalizeEntries(IEnumerable<ConfigEntry>? source) =>
        (source ?? Enumerable.Empty<ConfigEntry>())
            .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Key))
            .GroupBy(e => e.Key.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .Select(e => new ConfigEntry(e.Key.Trim(), e.Value ?? string.Empty, e.IsSecret))
            .ToList();

    private static List<string> NormalizeNames(IEnumerable<string>? source) =>
        (source ?? Enumerable.Empty<string>())
            .Select(x => (x ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
}

public sealed record RiskAssessment(IReadOnlyList<RiskTag> Tags, RiskLevel Level, int Score, IReadOnlyList<string> Reasons)
{
    public bool IsHigh => Level == RiskLevel.High;
}

public sealed class ExportTarget
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public HostType Host { get; set; } = HostType.ClaudeDesktop;
    public string Path { get; set; } = string.Empty;
    public string Scope { get; set; } = "user";
    public bool Managed { get; set; }
    public bool Enabled { get; set; } = true;
}

public class SnapshotInfo
{
    public long Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Note { get; set; } = string.Empty;
    public int ServerCount { get; set; }
    public int PayloadSize { get; set; }
}

public sealed class SnapshotRecord : SnapshotInfo
{
    public string PayloadJson { get; set; } = "{}";
}

public sealed class ValidationRun
{
    public long Id { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public int Total { get; set; }
    public int OkCount { get; set; }
    public int FailedCount { get; set; }
    public long DurationMs { get; set; }
}

public sealed class ValidationItem
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string ServerId { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public ValidationStatus Status { get; set; }
    public long LatencyMs { get; set; }
    public int ToolCount { get; set; }
    public string StderrExcerpt { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public DateTimeOffset CompletedAt { get; set; }
}

public sealed class ProbeResult
{
    public ValidationStatus Status { get; set; }
    public long LatencyMs { get; set; }
    public int ToolCount { get; set; }
    public string StderrExcerpt { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

public sealed class ValidationOutcome
{
    public ValidationRun Run { get; set; } = new();
    public List<ValidationItem> Items { get; set; } = new();
    public IReadOnlyDictionary<string, ValidationItem> LatestByServer =>
        Items.GroupBy(i => i.ServerId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CompletedAt).First());
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset Ts { get; set; } = DateTimeOffset.Now;
    public string? ServerId { get; set; }
    public string Event { get; set; } = string.Empty;
    public string Level { get; set; } = "info";
    public string DetailJson { get; set; } = "{}";
    public string Source { get; set; } = "db";
}

public sealed class ToolCacheEntry
{
    public string ServerId { get; set; } = string.Empty;
    public DateTimeOffset FetchedAt { get; set; }
    public string ToolsJson { get; set; } = "[]";
}

public static class AuditEvents
{
    public const string ServerCreated = "server.created";
    public const string ServerUpdated = "server.updated";
    public const string ServerDeleted = "server.deleted";
    public const string ServerEnabled = "server.enabled";
    public const string ServerDisabled = "server.disabled";
    public const string ServerHighRiskConfirmed = "server.high_risk_confirmed";
    public const string ImportApplied = "import.applied";
    public const string SnapshotCreated = "snapshot.created";
    public const string SnapshotRollback = "snapshot.rollback";
    public const string SnapshotPreRollback = "snapshot.pre_rollback";
    public const string ValidationCompleted = "validation.completed";
    public const string ExportCompleted = "export.completed";
    public const string ExportSkipped = "export.skipped";
    public const string ExportHighRiskConfirmed = "export.high_risk_confirmed";
    public const string ExportHighRiskDenied = "export.high_risk_denied";
    public const string ToolHighRiskConfirmed = "tool.high_risk_confirmed";
    public const string BridgeStart = "bridge.start";
    public const string BridgeHandshake = "bridge.handshake";
    public const string BridgeToolCall = "bridge.tool_call";
    public const string BridgeToolResult = "bridge.tool_result";
    public const string BridgeToolDenied = "bridge.tool_denied";
    public const string BridgeExit = "bridge.exit";
    public const string BridgeError = "bridge.error";
}
