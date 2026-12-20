using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using McpWorkbench.Core;

namespace McpWorkbench.Data;

public sealed class SqliteAuditRepository : IAuditRepository
{
    private readonly WorkbenchDatabase _db;

    public SqliteAuditRepository(WorkbenchDatabase db)
    {
        _db = db;
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        await SqliteRetry.ExecuteAsync(async () =>
        {
            await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
            await conn.ExecuteAsync(new CommandDefinition(
                "INSERT INTO audit_logs (ts, server_id, event, level, detail_json) VALUES (@ts, @serverId, @event, @level, @detail)",
                new
                {
                    ts = entry.Ts.ToString("O", CultureInfo.InvariantCulture),
                    serverId = entry.ServerId,
                    @event = entry.Event,
                    level = string.IsNullOrWhiteSpace(entry.Level) ? "info" : entry.Level,
                    detail = string.IsNullOrWhiteSpace(entry.DetailJson) ? "{}" : entry.DetailJson
                },
                cancellationToken: ct)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AuditEntry>> QueryAsync(int limit = 500, string? level = null, string? search = null, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var sql = new StringBuilder("SELECT id, ts, server_id, event, level, detail_json FROM audit_logs WHERE 1=1");
        var param = new DynamicParameters();
        param.Add("limit", Math.Clamp(limit, 1, 5000));
        if (!string.IsNullOrWhiteSpace(level) && !level.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND level = @level");
            param.Add("level", level);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            sql.Append(" AND (event LIKE @search OR IFNULL(server_id, '') LIKE @search OR detail_json LIKE @search)");
            param.Add("search", $"%{search.Trim()}%");
        }
        sql.Append(" ORDER BY id DESC LIMIT @limit");
        var rows = await conn.QueryAsync<AuditRow>(new CommandDefinition(sql.ToString(), param, cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(r => new AuditEntry
        {
            Id = r.Id,
            Ts = ParseTime(r.Ts),
            ServerId = r.ServerId,
            Event = r.Event,
            Level = r.Level,
            DetailJson = r.DetailJson,
            Source = "db"
        }).ToList();
    }

    private static DateTimeOffset ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTimeOffset.MinValue;

    private sealed class AuditRow
    {
        public long Id { get; set; }
        public string Ts { get; set; } = string.Empty;
        public string? ServerId { get; set; }
        public string Event { get; set; } = string.Empty;
        public string Level { get; set; } = "info";
        public string DetailJson { get; set; } = "{}";
    }
}

public sealed class ExportTargetRepository : IExportTargetRepository
{
    private readonly WorkbenchDatabase _db;

    public ExportTargetRepository(WorkbenchDatabase db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<ExportTarget>> GetExportTargetsAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<TargetRow>(new CommandDefinition(
            "SELECT id, host_type, path, scope, managed, enabled FROM export_targets ORDER BY host_type, scope, path",
            cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(Map).ToList();
    }

    public async Task<ExportTarget?> GetExportTargetAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<TargetRow>(new CommandDefinition(
            "SELECT id, host_type, path, scope, managed, enabled FROM export_targets WHERE id = @id",
            new { id }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null ? null : Map(row);
    }

    public async Task UpsertExportTargetAsync(ExportTarget target, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target.Id)) target.Id = Guid.NewGuid().ToString("N");
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO export_targets (id, host_type, path, scope, managed, enabled)
            VALUES (@Id, @HostType, @Path, @Scope, @Managed, @Enabled)
            ON CONFLICT(id) DO UPDATE SET
                host_type = excluded.host_type,
                path = excluded.path,
                scope = excluded.scope,
                managed = excluded.managed,
                enabled = excluded.enabled
            """,
            new
            {
                target.Id,
                HostType = target.Host.ToKey(),
                target.Path,
                target.Scope,
                Managed = target.Managed ? 1 : 0,
                Enabled = target.Enabled ? 1 : 0
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task DeleteExportTargetAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition("DELETE FROM export_targets WHERE id = @id", new { id }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private static ExportTarget Map(TargetRow row) => new()
    {
        Id = row.Id,
        Host = EnumKeys.ParseHost(row.HostType),
        Path = row.Path,
        Scope = row.Scope,
        Managed = row.Managed != 0,
        Enabled = row.Enabled != 0
    };

    private sealed class TargetRow
    {
        public string Id { get; set; } = string.Empty;
        public string HostType { get; set; } = "claude";
        public string Path { get; set; } = string.Empty;
        public string Scope { get; set; } = "user";
        public long Managed { get; set; }
        public long Enabled { get; set; }
    }
}

public sealed class SettingsStore : ISettingsStore
{
    private readonly WorkbenchDatabase _db;

    public SettingsStore(WorkbenchDatabase db)
    {
        _db = db;
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        return await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT value FROM app_settings WHERE key = @key", new { key }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO app_settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            new { key, value }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<SettingRow>(new CommandDefinition("SELECT key, value FROM app_settings", cancellationToken: ct)).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
    }

    private sealed class SettingRow
    {
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }
}

/// <summary>追加式 JSONL 导出审计；与主库完全解耦。</summary>
public sealed class JsonlExportAuditSink : IExportAuditSink
{
    private readonly string _path;
    private readonly object _gate = new();

    public JsonlExportAuditSink(WorkspacePaths paths)
    {
        _path = paths.ExportAuditFile;
        Directory.CreateDirectory(paths.LogsDir);
    }

    public string FilePath => _path;

    public Task WriteAsync(AuditEntry entry, CancellationToken ct = default)
    {
        var payload = new AuditEntry
        {
            Id = 0,
            Ts = entry.Ts,
            ServerId = entry.ServerId,
            Event = entry.Event,
            Level = string.IsNullOrWhiteSpace(entry.Level) ? "info" : entry.Level,
            DetailJson = string.IsNullOrWhiteSpace(entry.DetailJson) ? "{}" : entry.DetailJson,
            Source = "export"
        };
        var line = JsonSerializer.Serialize(payload, JsonDefaults.Compact) + "\n";
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, line, new UTF8Encoding(false));
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int limit = 500, CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return Task.FromResult<IReadOnlyList<AuditEntry>>(Array.Empty<AuditEntry>());
        var result = new List<AuditEntry>();
        lock (_gate)
        {
            string[] lines;
            using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                lines = reader.ReadToEnd().Split('\n');
            }
            foreach (var line in Enumerable.Reverse(lines))
            {
                if (result.Count >= Math.Max(1, limit)) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<AuditEntry>(line, JsonDefaults.Compact);
                    if (entry is null) continue;
                    entry.Source = "export";
                    result.Add(entry);
                }
                catch (JsonException)
                {
                    // 忽略损坏行
                }
            }
        }
        for (var i = 0; i < result.Count; i++) result[i].Id = -(i + 1);
        return Task.FromResult<IReadOnlyList<AuditEntry>>(result);
    }
}
