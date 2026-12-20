using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpWorkbench.Core;

public sealed class SnapshotPayload
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("servers")] public List<SnapshotServer> Servers { get; set; } = new();
}

public sealed class SnapshotServer
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("transport")] public string Transport { get; set; } = "stdio";
    [JsonPropertyName("command")] public string Command { get; set; } = string.Empty;
    [JsonPropertyName("args")] public List<string> Args { get; set; } = new();
    [JsonPropertyName("cwd")] public string Cwd { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("env")] public List<EncryptedEntry> Env { get; set; } = new();
    [JsonPropertyName("headers")] public List<EncryptedEntry> Headers { get; set; } = new();
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("risk_tags")] public List<string> RiskTags { get; set; } = new();
    [JsonPropertyName("tool_allow")] public List<string> ToolAllowList { get; set; } = new();
    [JsonPropertyName("tool_deny")] public List<string> ToolDenyList { get; set; } = new();
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = string.Empty;
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = string.Empty;
}

public static class SnapshotPayloadCodec
{
    public static SnapshotPayload FromServers(IEnumerable<ServerDefinition> servers, ISecretProtector protector)
    {
        var payload = new SnapshotPayload { Version = 1 };
        foreach (var s in servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Name, StringComparer.Ordinal))
        {
            payload.Servers.Add(new SnapshotServer
            {
                Id = s.Id,
                Name = s.Name,
                Description = s.Description,
                Transport = s.Transport.ToKey(),
                Command = s.Command,
                Args = new List<string>(s.Args),
                Cwd = s.Cwd,
                Url = s.Url,
                Env = ConfigCodec.Encrypt(s.Env, protector),
                Headers = ConfigCodec.Encrypt(s.Headers, protector),
                Enabled = s.Enabled,
                RiskTags = s.RiskTags.Select(t => t.ToKey()).ToList(),
                ToolAllowList = new List<string>(s.ToolAllowList),
                ToolDenyList = new List<string>(s.ToolDenyList),
                CreatedAt = s.CreatedAt.ToString("O"),
                UpdatedAt = s.UpdatedAt.ToString("O")
            });
        }
        return payload;
    }

    public static string Serialize(SnapshotPayload payload) => JsonSerializer.Serialize(payload, JsonDefaults.Compact);

    public static SnapshotPayload Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("快照内容为空");
        var payload = JsonSerializer.Deserialize<SnapshotPayload>(json, JsonDefaults.Compact)
                      ?? throw new InvalidOperationException("快照内容无法解析");
        if (payload.Servers is null) payload.Servers = new List<SnapshotServer>();
        foreach (var server in payload.Servers)
        {
            server.Args ??= new List<string>();
            server.Env ??= new List<EncryptedEntry>();
            server.Headers ??= new List<EncryptedEntry>();
            server.RiskTags ??= new List<string>();
            server.ToolAllowList ??= new List<string>();
            server.ToolDenyList ??= new List<string>();
        }
        return payload;
    }

    public static ServerDefinition ToServer(SnapshotServer snap, ISecretProtector protector)
    {
        var server = new ServerDefinition
        {
            Id = snap.Id,
            Name = snap.Name,
            Description = snap.Description,
            Transport = EnumKeys.ParseTransport(snap.Transport),
            Command = snap.Command,
            Args = new List<string>(snap.Args),
            Cwd = snap.Cwd,
            Url = snap.Url,
            Env = ConfigCodec.Decrypt(snap.Env, protector),
            Headers = ConfigCodec.Decrypt(snap.Headers, protector),
            Enabled = snap.Enabled,
            RiskTags = snap.RiskTags.Select(EnumKeys.ParseRiskTag).ToList(),
            ToolAllowList = new List<string>(snap.ToolAllowList),
            ToolDenyList = new List<string>(snap.ToolDenyList),
            CreatedAt = ParseTime(snap.CreatedAt),
            UpdatedAt = ParseTime(snap.UpdatedAt)
        };
        return server;
    }

    private static DateTimeOffset ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTimeOffset.Now;
}

public sealed class FieldChange
{
    public string Field { get; set; } = string.Empty;
    public string OldValue { get; set; } = string.Empty;
    public string NewValue { get; set; } = string.Empty;
    public bool IsSecret { get; set; }
    public bool Changed => !string.Equals(OldValue, NewValue, StringComparison.Ordinal);
}

public sealed class SnapshotChange
{
    public string Kind { get; set; } = "modified";
    public string ServerId { get; set; } = string.Empty;
    public string OldName { get; set; } = string.Empty;
    public string NewName { get; set; } = string.Empty;
    public string OldLevel { get; set; } = string.Empty;
    public string NewLevel { get; set; } = string.Empty;
    public List<FieldChange> Fields { get; set; } = new();
}

public sealed class SnapshotDiff
{
    public long FromSnapshotId { get; set; }
    public long ToSnapshotId { get; set; }
    public string FromLabel { get; set; } = string.Empty;
    public string ToLabel { get; set; } = string.Empty;
    public List<SnapshotChange> Added { get; set; } = new();
    public List<SnapshotChange> Removed { get; set; } = new();
    public List<SnapshotChange> Modified { get; set; } = new();
    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Modified.Count > 0;
}

public sealed class RollbackResult
{
    public SnapshotInfo Target { get; set; } = new();
    public SnapshotInfo PreRollback { get; set; } = new();
    public int RestoredCount { get; set; }
}

/// <summary>快照编排：创建、任意两快照 diff、事务回滚（回滚前自动留档）。</summary>
public sealed class SnapshotService
{
    private readonly IWorkbenchRepository _repo;
    private readonly ISecretProtector _protector;
    private readonly IAuditRepository _audit;
    private readonly WorkbenchLog? _log;

    public SnapshotService(IWorkbenchRepository repo, ISecretProtector protector, IAuditRepository audit, WorkbenchLog? log = null)
    {
        _repo = repo;
        _protector = protector;
        _audit = audit;
        _log = log;
    }

    public async Task<SnapshotInfo> CreateAsync(string note, CancellationToken ct = default)
    {
        var servers = await _repo.GetAllServersAsync(ct).ConfigureAwait(false);
        var payload = SnapshotPayloadCodec.FromServers(servers, _protector);
        var json = SnapshotPayloadCodec.Serialize(payload);
        var created = await _repo.CreateSnapshotAsync(note ?? string.Empty, json, payload.Servers.Count, ct).ConfigureAwait(false);
        await _audit.WriteAsync(new AuditEntry
        {
            Ts = DateTimeOffset.Now,
            Event = AuditEvents.SnapshotCreated,
            Level = "info",
            DetailJson = JsonSerializer.Serialize(new { snapshotId = created.Id, serverCount = created.ServerCount, note = created.Note }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        _log?.Info($"创建快照 #{created.Id}：{created.ServerCount} 个服务（{created.Note}）");
        return created;
    }

    public Task<IReadOnlyList<SnapshotInfo>> GetSnapshotsAsync(CancellationToken ct = default) => _repo.GetSnapshotsAsync(ct);

    public Task<SnapshotRecord?> GetSnapshotAsync(long id, CancellationToken ct = default) => _repo.GetSnapshotAsync(id, ct);

    public async Task<SnapshotDiff> DiffAsync(long fromSnapshotId, long toSnapshotId, CancellationToken ct = default)
    {
        var from = await _repo.GetSnapshotAsync(fromSnapshotId, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"快照 #{fromSnapshotId} 不存在");
        var to = await _repo.GetSnapshotAsync(toSnapshotId, ct).ConfigureAwait(false)
                  ?? throw new InvalidOperationException($"快照 #{toSnapshotId} 不存在");
        return Diff(from, to, _protector);
    }

    public static SnapshotDiff Diff(SnapshotRecord from, SnapshotRecord to, ISecretProtector protector)
    {
        var a = SnapshotPayloadCodec.Deserialize(from.PayloadJson);
        var b = SnapshotPayloadCodec.Deserialize(to.PayloadJson);
        var mapA = a.Servers.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var mapB = b.Servers.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var diff = new SnapshotDiff
        {
            FromSnapshotId = from.Id,
            ToSnapshotId = to.Id,
            FromLabel = FormatLabel(from),
            ToLabel = FormatLabel(to)
        };

        foreach (var old in a.Servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!mapB.ContainsKey(old.Id))
            {
                var risk = RiskEngine.Assess(SnapshotPayloadCodec.ToServer(old, protector));
                diff.Removed.Add(new SnapshotChange
                {
                    Kind = "removed",
                    ServerId = old.Id,
                    OldName = old.Name,
                    NewName = old.Name,
                    OldLevel = RiskEngine.DisplayName(risk.Level),
                    NewLevel = string.Empty,
                    Fields = new List<FieldChange>()
                });
            }
        }

        foreach (var next in b.Servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!mapA.TryGetValue(next.Id, out var old))
            {
                var risk = RiskEngine.Assess(SnapshotPayloadCodec.ToServer(next, protector));
                diff.Added.Add(new SnapshotChange
                {
                    Kind = "added",
                    ServerId = next.Id,
                    OldName = next.Name,
                    NewName = next.Name,
                    OldLevel = string.Empty,
                    NewLevel = RiskEngine.DisplayName(risk.Level),
                    Fields = new List<FieldChange>()
                });
                continue;
            }

            var oldServer = SnapshotPayloadCodec.ToServer(old, protector);
            var newServer = SnapshotPayloadCodec.ToServer(next, protector);
            var fields = CompareServers(oldServer, newServer);
            if (fields.Count > 0)
            {
                var oldRisk = RiskEngine.Assess(oldServer);
                var newRisk = RiskEngine.Assess(newServer);
                diff.Modified.Add(new SnapshotChange
                {
                    Kind = "modified",
                    ServerId = next.Id,
                    OldName = old.Name,
                    NewName = next.Name,
                    OldLevel = RiskEngine.DisplayName(oldRisk.Level),
                    NewLevel = RiskEngine.DisplayName(newRisk.Level),
                    Fields = fields
                });
            }
        }
        diff.Added = diff.Added.OrderBy(c => c.NewName, StringComparer.OrdinalIgnoreCase).ToList();
        diff.Removed = diff.Removed.OrderBy(c => c.OldName, StringComparer.OrdinalIgnoreCase).ToList();
        diff.Modified = diff.Modified.OrderBy(c => c.NewName, StringComparer.OrdinalIgnoreCase).ToList();
        return diff;
    }

    private static List<FieldChange> CompareServers(ServerDefinition oldServer, ServerDefinition next)
    {
        var fields = new List<FieldChange>();
        void Add(string field, string? a, string? b, bool secret = false)
        {
            var oldText = secret ? Mask(a) : a ?? string.Empty;
            var newText = secret ? Mask(b) : b ?? string.Empty;
            var oldRaw = a ?? string.Empty;
            var newRaw = b ?? string.Empty;
            if (!string.Equals(oldRaw, newRaw, StringComparison.Ordinal))
                fields.Add(new FieldChange { Field = field, OldValue = oldText, NewValue = newText, IsSecret = secret });
        }

        Add("名称", oldServer.Name, next.Name);
        Add("描述", oldServer.Description, next.Description);
        Add("传输", oldServer.Transport.ToKey(), next.Transport.ToKey());
        Add("命令", oldServer.Command, next.Command);
        Add("参数", string.Join(" ", oldServer.Args), string.Join(" ", next.Args));
        Add("工作目录", oldServer.Cwd, next.Cwd);
        Add("URL", oldServer.Url, next.Url);
        Add("启用", oldServer.Enabled ? "是" : "否", next.Enabled ? "是" : "否");
        Add("策略：允许名单", string.Join(", ", oldServer.ToolAllowList), string.Join(", ", next.ToolAllowList));
        Add("策略：拒绝名单", string.Join(", ", oldServer.ToolDenyList), string.Join(", ", next.ToolDenyList));

        CompareEntries("环境变量", oldServer.Env, next.Env, fields);
        CompareEntries("Header", oldServer.Headers, next.Headers, fields);
        return fields;
    }

    private static void CompareEntries(string prefix, List<ConfigEntry> oldEntries, List<ConfigEntry> newEntries, List<FieldChange> fields)
    {
        var a = oldEntries.GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        var b = newEntries.GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            a.TryGetValue(key, out var oldEntry);
            b.TryGetValue(key, out var newEntry);
            if (oldEntry is null)
            {
                fields.Add(new FieldChange
                {
                    Field = $"{prefix} + {key}",
                    OldValue = string.Empty,
                    NewValue = newEntry!.IsSecret ? Mask(newEntry!.Value) : newEntry!.Value,
                    IsSecret = newEntry!.IsSecret
                });
            }
            else if (newEntry is null)
            {
                fields.Add(new FieldChange
                {
                    Field = $"{prefix} − {key}",
                    OldValue = oldEntry.IsSecret ? Mask(oldEntry.Value) : oldEntry.Value,
                    NewValue = string.Empty,
                    IsSecret = oldEntry.IsSecret
                });
            }
            else if (!string.Equals(oldEntry.Value, newEntry.Value, StringComparison.Ordinal) || oldEntry.IsSecret != newEntry.IsSecret)
            {
                var secret = oldEntry.IsSecret || newEntry.IsSecret;
                fields.Add(new FieldChange
                {
                    Field = $"{prefix} · {key}",
                    OldValue = secret ? Mask(oldEntry.Value) : oldEntry.Value,
                    NewValue = secret ? Mask(newEntry.Value) : newEntry.Value,
                    IsSecret = secret
                });
            }
        }
    }

    private static string Mask(string? secret)
    {
        var value = secret ?? string.Empty;
        if (value.Length == 0) return "（空）";
        return Masking.DotsAndTail(value);
    }

    private static string FormatLabel(SnapshotInfo s) => $"#{s.Id} · {s.CreatedAt:MM-dd HH:mm} · {s.Note}";

    public async Task<RollbackResult> RollbackAsync(long snapshotId, CancellationToken ct = default)
    {
        var target = await _repo.GetSnapshotAsync(snapshotId, ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"快照 #{snapshotId} 不存在");
        var payload = SnapshotPayloadCodec.Deserialize(target.PayloadJson);
        if (payload.Version != 1) throw new InvalidOperationException($"不支持的快照版本：{payload.Version}");

        // 回滚前先自动留档
        var pre = await CreateAsync($"回滚前自动快照（目标 #{snapshotId}）", ct).ConfigureAwait(false);
        await _repo.RollbackSnapshotAsync(target.PayloadJson, ct).ConfigureAwait(false);
        await _audit.WriteAsync(new AuditEntry
        {
            Ts = DateTimeOffset.Now,
            Event = AuditEvents.SnapshotRollback,
            Level = "warn",
            DetailJson = JsonSerializer.Serialize(new { targetSnapshotId = snapshotId, preRollbackSnapshotId = pre.Id, restored = payload.Servers.Count }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        _log?.Info($"已回滚到快照 #{snapshotId}，回滚前快照 #{pre.Id}");
        return new RollbackResult
        {
            Target = target,
            PreRollback = pre,
            RestoredCount = payload.Servers.Count
        };
    }
}
