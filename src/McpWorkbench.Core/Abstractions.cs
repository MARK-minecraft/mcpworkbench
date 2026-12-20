namespace McpWorkbench.Core;

public interface IReadOnlyServerRepository
{
    Task<IReadOnlyList<ServerDefinition>> GetAllServersAsync(CancellationToken ct = default);
    Task<ServerDefinition?> GetServerAsync(string id, CancellationToken ct = default);
}

/// <summary>完整工作台仓储。导出服务只允许依赖 <see cref="IReadOnlyServerRepository"/>，从类型层面保证单向导出。</summary>
public interface IWorkbenchRepository : IReadOnlyServerRepository
{
    Task UpsertServerAsync(ServerDefinition server, CancellationToken ct = default);
    Task UpsertServersAsync(IReadOnlyList<ServerDefinition> servers, CancellationToken ct = default);
    Task DeleteServerAsync(string id, CancellationToken ct = default);
    Task DeleteServersAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);
    Task SetServerEnabledAsync(string id, bool enabled, CancellationToken ct = default);

    Task<SnapshotInfo> CreateSnapshotAsync(string note, string payloadJson, int serverCount, CancellationToken ct = default);
    Task<IReadOnlyList<SnapshotInfo>> GetSnapshotsAsync(CancellationToken ct = default);
    Task<SnapshotRecord?> GetSnapshotAsync(long id, CancellationToken ct = default);
    Task RollbackSnapshotAsync(string payloadJson, CancellationToken ct = default);

    Task<long> SaveValidationRunAsync(ValidationRun run, IReadOnlyList<ValidationItem> items, CancellationToken ct = default);
    Task<IReadOnlyList<ValidationRun>> GetValidationRunsAsync(int limit = 30, CancellationToken ct = default);
    Task<IReadOnlyList<ValidationItem>> GetLatestValidationItemsAsync(CancellationToken ct = default);

    Task SaveToolCacheAsync(ToolCacheEntry entry, CancellationToken ct = default);
    Task<ToolCacheEntry?> GetToolCacheAsync(string serverId, CancellationToken ct = default);
}

public interface IAuditRepository
{
    Task WriteAsync(AuditEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEntry>> QueryAsync(int limit = 500, string? level = null, string? search = null, CancellationToken ct = default);
}

/// <summary>导出审计落盘接口。导出过程只写独立 JSONL 审计文件，绝不触碰主库，保证主库文件哈希不变。</summary>
public interface IExportAuditSink
{
    Task WriteAsync(AuditEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int limit = 500, CancellationToken ct = default);
}

public interface IReadOnlyExportTargetRepository
{
    Task<IReadOnlyList<ExportTarget>> GetExportTargetsAsync(CancellationToken ct = default);
    Task<ExportTarget?> GetExportTargetAsync(string id, CancellationToken ct = default);
}

public interface IExportTargetRepository : IReadOnlyExportTargetRepository
{
    Task UpsertExportTargetAsync(ExportTarget target, CancellationToken ct = default);
    Task DeleteExportTargetAsync(string id, CancellationToken ct = default);
}

public interface ISettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default);
}

public sealed class RiskConfirmationRequest
{
    public string Operation { get; init; } = string.Empty;
    public string Verb { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public IReadOnlyList<ServerDefinition> Servers { get; init; } = Array.Empty<ServerDefinition>();
    public IReadOnlyList<RiskAssessment> Assessments { get; init; } = Array.Empty<RiskAssessment>();
}

/// <summary>高风险操作（启用 / 导出 / 工具调用）前的强制确认入口。UI 弹窗，测试注入替身。</summary>
public interface IRiskConfirmation
{
    Task<bool> ConfirmAsync(RiskConfirmationRequest request, CancellationToken ct = default);
}

/// <summary>Runtime 提供的单服务探针；Core 的批量校验只依赖此抽象。</summary>
public interface IValidationProbe
{
    Task<ProbeResult> ProbeAsync(ServerDefinition server, TimeSpan timeout, CancellationToken ct = default);
}

public static class SettingsKeys
{
    public const string RequestTimeoutSeconds = "request_timeout_seconds";
    public const string ValidationTimeoutSeconds = "validation_timeout_seconds";
    public const string MaskStyle = "mask_style";
    public const string AutoSnapshotBeforeDelete = "auto_snapshot_before_delete";
    public const string ConfirmHighRisk = "confirm_high_risk";
    public const string UpdateFeedUrl = "update_feed_url";
    public const string Language = "language";
}
