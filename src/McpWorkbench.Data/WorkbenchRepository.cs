using System.Globalization;
using System.Text.Json;
using Dapper;
using McpWorkbench.Core;
using Microsoft.Data.Sqlite;

namespace McpWorkbench.Data;

public sealed class WorkbenchRepository : IWorkbenchRepository
{
    private readonly WorkbenchDatabase _db;
    private readonly ISecretProtector _protector;

    public WorkbenchRepository(WorkbenchDatabase db, ISecretProtector protector)
    {
        _db = db;
        _protector = protector;
    }

    // ---------- servers ----------

    public async Task<IReadOnlyList<ServerDefinition>> GetAllServersAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        return await LoadServersAsync(conn, null, null, ct).ConfigureAwait(false);
    }

    public async Task<ServerDefinition?> GetServerAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var list = await LoadServersAsync(conn, null, id, ct).ConfigureAwait(false);
        return list.FirstOrDefault();
    }

    public async Task UpsertServerAsync(ServerDefinition server, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction();
        await UpsertCoreAsync(conn, tx, server, ct).ConfigureAwait(false);
        tx.Commit();
    }

    public async Task UpsertServersAsync(IReadOnlyList<ServerDefinition> servers, CancellationToken ct = default)
    {
        if (servers.Count == 0) return;
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction();
        foreach (var server in servers)
            await UpsertCoreAsync(conn, tx, server, ct).ConfigureAwait(false);
        tx.Commit();
    }

    public async Task DeleteServerAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition("DELETE FROM servers WHERE id = @id", new { id }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task DeleteServersAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction();
        foreach (var id in ids)
            await conn.ExecuteAsync(new CommandDefinition("DELETE FROM servers WHERE id = @id", new { id }, tx, cancellationToken: ct)).ConfigureAwait(false);
        tx.Commit();
    }

    public async Task SetServerEnabledAsync(string id, bool enabled, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE servers SET enabled = @enabled, updated_at = @now WHERE id = @id",
            new { id, enabled = enabled ? 1 : 0, now = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture) },
            cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task UpsertCoreAsync(SqliteConnection conn, SqliteTransaction tx, ServerDefinition server, CancellationToken ct)
    {
        var headersJson = ConfigCodec.EncryptToJson(server.Headers, _protector);
        var argsJson = JsonSerializer.Serialize(server.Args ?? new List<string>(), JsonDefaults.Compact);
        var allowJson = JsonSerializer.Serialize(server.ToolAllowList ?? new List<string>(), JsonDefaults.Compact);
        var denyJson = JsonSerializer.Serialize(server.ToolDenyList ?? new List<string>(), JsonDefaults.Compact);

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO servers (id, name, description, transport, command, args_json, cwd, url, headers_json, enabled, tool_allow_json, tool_deny_json, created_at, updated_at)
            VALUES (@Id, @Name, @Description, @Transport, @Command, @ArgsJson, @Cwd, @Url, @HeadersJson, @Enabled, @AllowJson, @DenyJson, @CreatedAt, @UpdatedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                description = excluded.description,
                transport = excluded.transport,
                command = excluded.command,
                args_json = excluded.args_json,
                cwd = excluded.cwd,
                url = excluded.url,
                headers_json = excluded.headers_json,
                enabled = excluded.enabled,
                tool_allow_json = excluded.tool_allow_json,
                tool_deny_json = excluded.tool_deny_json,
                updated_at = excluded.updated_at;
            """,
            new
            {
                server.Id,
                server.Name,
                server.Description,
                Transport = server.Transport.ToKey(),
                server.Command,
                ArgsJson = argsJson,
                server.Cwd,
                server.Url,
                HeadersJson = headersJson,
                Enabled = server.Enabled ? 1 : 0,
                AllowJson = allowJson,
                DenyJson = denyJson,
                CreatedAt = server.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
                UpdatedAt = server.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)
            }, tx, cancellationToken: ct)).ConfigureAwait(false);

        await conn.ExecuteAsync(new CommandDefinition("DELETE FROM server_env WHERE server_id = @id; DELETE FROM server_risks WHERE server_id = @id;", new { id = server.Id }, tx, cancellationToken: ct)).ConfigureAwait(false);

        foreach (var entry in server.Env ?? new List<ConfigEntry>())
        {
            var key = (entry.Key ?? string.Empty).Trim();
            if (key.Length == 0) continue;
            await conn.ExecuteAsync(new CommandDefinition(
                "INSERT INTO server_env (server_id, key, value_encrypted, is_secret) VALUES (@serverId, @key, @cipher, @isSecret)",
                new { serverId = server.Id, key, cipher = _protector.Protect(entry.Value ?? string.Empty), isSecret = entry.IsSecret ? 1 : 0 },
                tx, cancellationToken: ct)).ConfigureAwait(false);
        }

        var riskTags = (server.RiskTags ?? new List<RiskTag>()).Distinct().ToList();
        foreach (var tag in riskTags)
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "INSERT INTO server_risks (server_id, tag) VALUES (@serverId, @tag)",
                new { serverId = server.Id, tag = tag.ToKey() }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }
    }

    private async Task<List<ServerDefinition>> LoadServersAsync(SqliteConnection conn, SqliteTransaction? tx, string? id, CancellationToken ct)
    {
        var where = id is null ? string.Empty : " WHERE id = @id";
        var whereChild = id is null ? string.Empty : " WHERE server_id = @id";
        var param = new { id };

        var rows = (await conn.QueryAsync<ServerRow>(new CommandDefinition(
            "SELECT id, name, description, transport, command, args_json, cwd, url, headers_json, enabled, tool_allow_json, tool_deny_json, created_at, updated_at FROM servers" + where + " ORDER BY name COLLATE NOCASE, id",
            param, tx, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        if (rows.Count == 0) return new List<ServerDefinition>();

        var envRows = (await conn.QueryAsync<EnvRow>(new CommandDefinition(
            "SELECT server_id, key, value_encrypted, is_secret FROM server_env" + whereChild + " ORDER BY key COLLATE NOCASE",
            param, tx, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        var riskRows = (await conn.QueryAsync<RiskRow>(new CommandDefinition(
            "SELECT server_id, tag FROM server_risks" + whereChild, param, tx, cancellationToken: ct)).ConfigureAwait(false)).ToList();

        var envByServer = envRows.GroupBy(r => r.ServerId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var riskByServer = riskRows.GroupBy(r => r.ServerId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(r => EnumKeys.ParseRiskTag(r.Tag)).ToList(), StringComparer.Ordinal);

        var result = new List<ServerDefinition>(rows.Count);
        foreach (var row in rows)
        {
            envByServer.TryGetValue(row.Id, out var env);
            riskByServer.TryGetValue(row.Id, out var risks);
            var server = new ServerDefinition
            {
                Id = row.Id,
                Name = row.Name,
                Description = row.Description,
                Transport = EnumKeys.ParseTransport(row.Transport),
                Command = row.Command,
                Args = DeserializeStringList(row.ArgsJson),
                Cwd = row.Cwd,
                Url = row.Url,
                Headers = ConfigCodec.DecryptFromJson(row.HeadersJson, _protector),
                Env = env is null
                    ? new List<ConfigEntry>()
                    : ConfigCodec.Decrypt(env.Select(e => new EncryptedEntry { Key = e.Key, Value = e.ValueEncrypted, IsSecret = e.IsSecret != 0 }), _protector),
                Enabled = row.Enabled != 0,
                RiskTags = risks ?? new List<RiskTag>(),
                ToolAllowList = DeserializeStringList(row.ToolAllowJson),
                ToolDenyList = DeserializeStringList(row.ToolDenyJson),
                CreatedAt = ParseTime(row.CreatedAt),
                UpdatedAt = ParseTime(row.UpdatedAt)
            };
            result.Add(server);
        }
        return result;
    }

    // ---------- snapshots ----------

    public async Task<SnapshotInfo> CreateSnapshotAsync(string note, string payloadJson, int serverCount, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction();
        var now = DateTimeOffset.Now;
        await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO snapshots (created_at, note, server_count, payload_json) VALUES (@createdAt, @note, @serverCount, @payload)",
            new { createdAt = now.ToString("O", CultureInfo.InvariantCulture), note, serverCount, payload = payloadJson }, tx, cancellationToken: ct)).ConfigureAwait(false);
        var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT last_insert_rowid()", transaction: tx, cancellationToken: ct)).ConfigureAwait(false);
        tx.Commit();
        return new SnapshotInfo
        {
            Id = id,
            CreatedAt = now,
            Note = note,
            ServerCount = serverCount,
            PayloadSize = payloadJson.Length
        };
    }

    public async Task<IReadOnlyList<SnapshotInfo>> GetSnapshotsAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<SnapshotRow>(new CommandDefinition(
            "SELECT id, created_at, note, server_count, length(payload_json) AS payload_size FROM snapshots ORDER BY id DESC",
            cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(r => new SnapshotInfo
        {
            Id = r.Id,
            CreatedAt = ParseTime(r.CreatedAt),
            Note = r.Note,
            ServerCount = (int)r.ServerCount,
            PayloadSize = (int)r.PayloadSize
        }).ToList();
    }

    public async Task<SnapshotRecord?> GetSnapshotAsync(long id, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<SnapshotRow>(new CommandDefinition(
            "SELECT id, created_at, note, server_count, payload_json, length(payload_json) AS payload_size FROM snapshots WHERE id = @id",
            new { id }, cancellationToken: ct)).ConfigureAwait(false);
        if (row is null) return null;
        return new SnapshotRecord
        {
            Id = row.Id,
            CreatedAt = ParseTime(row.CreatedAt),
            Note = row.Note,
            ServerCount = (int)row.ServerCount,
            PayloadSize = (int)row.PayloadSize,
            PayloadJson = row.PayloadJson
        };
    }

    public async Task RollbackSnapshotAsync(string payloadJson, CancellationToken ct = default)
    {
        var payload = SnapshotPayloadCodec.Deserialize(payloadJson);
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction();
        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM server_risks; DELETE FROM server_env; DELETE FROM tool_cache; DELETE FROM servers;",
            transaction: tx, cancellationToken: ct)).ConfigureAwait(false);

        foreach (var snap in payload.Servers)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO servers (id, name, description, transport, command, args_json, cwd, url, headers_json, enabled, tool_allow_json, tool_deny_json, created_at, updated_at)
                VALUES (@Id, @Name, @Description, @Transport, @Command, @ArgsJson, @Cwd, @Url, @HeadersJson, @Enabled, @AllowJson, @DenyJson, @CreatedAt, @UpdatedAt)
                """,
                new
                {
                    snap.Id,
                    snap.Name,
                    snap.Description,
                    Transport = EnumKeys.ParseTransport(snap.Transport).ToKey(),
                    snap.Command,
                    ArgsJson = JsonSerializer.Serialize(snap.Args, JsonDefaults.Compact),
                    snap.Cwd,
                    snap.Url,
                    HeadersJson = JsonSerializer.Serialize(snap.Headers, JsonDefaults.Compact),
                    Enabled = snap.Enabled ? 1 : 0,
                    AllowJson = JsonSerializer.Serialize(snap.ToolAllowList, JsonDefaults.Compact),
                    DenyJson = JsonSerializer.Serialize(snap.ToolDenyList, JsonDefaults.Compact),
                    CreatedAt = string.IsNullOrWhiteSpace(snap.CreatedAt) ? DateTimeOffset.Now.ToString("O") : snap.CreatedAt,
                    UpdatedAt = string.IsNullOrWhiteSpace(snap.UpdatedAt) ? DateTimeOffset.Now.ToString("O") : snap.UpdatedAt
                }, tx, cancellationToken: ct)).ConfigureAwait(false);

            foreach (var env in snap.Env)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO server_env (server_id, key, value_encrypted, is_secret) VALUES (@serverId, @key, @cipher, @isSecret)",
                    new { serverId = snap.Id, key = env.Key, cipher = env.Value, isSecret = env.IsSecret ? 1 : 0 }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
            foreach (var tag in snap.RiskTags.Distinct())
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    "INSERT OR IGNORE INTO server_risks (server_id, tag) VALUES (@serverId, @tag)",
                    new { serverId = snap.Id, tag = tag }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
        }
        tx.Commit();
    }

    // ---------- validation ----------

    public async Task<long> SaveValidationRunAsync(ValidationRun run, IReadOnlyList<ValidationItem> items, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction();
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO validation_runs (started_at, finished_at, total, ok_count, failed_count, duration_ms)
            VALUES (@StartedAt, @FinishedAt, @Total, @OkCount, @FailedCount, @DurationMs)
            """,
            new
            {
                StartedAt = run.StartedAt.ToString("O", CultureInfo.InvariantCulture),
                FinishedAt = run.FinishedAt.ToString("O", CultureInfo.InvariantCulture),
                run.Total,
                run.OkCount,
                run.FailedCount,
                run.DurationMs
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        var runId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("SELECT last_insert_rowid()", transaction: tx, cancellationToken: ct)).ConfigureAwait(false);
        foreach (var item in items)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO validation_items (run_id, server_id, server_name, status, latency_ms, tool_count, stderr_excerpt, error, completed_at)
                VALUES (@runId, @serverId, @serverName, @status, @latencyMs, @toolCount, @stderr, @error, @completedAt)
                """,
                new
                {
                    runId,
                    serverId = item.ServerId,
                    serverName = item.ServerName,
                    status = item.Status.ToKey(),
                    latencyMs = item.LatencyMs,
                    toolCount = item.ToolCount,
                    stderr = item.StderrExcerpt ?? string.Empty,
                    error = item.Error ?? string.Empty,
                    completedAt = item.CompletedAt.ToString("O", CultureInfo.InvariantCulture)
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }
        tx.Commit();
        return runId;
    }

    public async Task<IReadOnlyList<ValidationRun>> GetValidationRunsAsync(int limit = 30, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ValidationRunRow>(new CommandDefinition(
            "SELECT id, started_at, finished_at, total, ok_count, failed_count, duration_ms FROM validation_runs ORDER BY id DESC LIMIT @limit",
            new { limit }, cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(r => new ValidationRun
        {
            Id = r.Id,
            StartedAt = ParseTime(r.StartedAt),
            FinishedAt = ParseTime(r.FinishedAt),
            Total = (int)r.Total,
            OkCount = (int)r.OkCount,
            FailedCount = (int)r.FailedCount,
            DurationMs = r.DurationMs
        }).ToList();
    }

    public async Task<IReadOnlyList<ValidationItem>> GetLatestValidationItemsAsync(CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ValidationItemRow>(new CommandDefinition("""
            SELECT id, run_id, server_id, server_name, status, latency_ms, tool_count, stderr_excerpt, error, completed_at
            FROM validation_items
            WHERE run_id = (SELECT MAX(id) FROM validation_runs)
            ORDER BY server_name COLLATE NOCASE
            """, cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(MapItem).ToList();
    }

    private static ValidationItem MapItem(ValidationItemRow r) => new()
    {
        Id = r.Id,
        RunId = r.RunId,
        ServerId = r.ServerId,
        ServerName = r.ServerName,
        Status = EnumKeys.ParseValidationStatus(r.Status),
        LatencyMs = r.LatencyMs,
        ToolCount = (int)r.ToolCount,
        StderrExcerpt = r.StderrExcerpt,
        Error = r.Error,
        CompletedAt = ParseTime(r.CompletedAt)
    };

    // ---------- tool cache ----------

    public async Task SaveToolCacheAsync(ToolCacheEntry entry, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO tool_cache (server_id, fetched_at, tools_json) VALUES (@serverId, @fetchedAt, @toolsJson)
            ON CONFLICT(server_id) DO UPDATE SET fetched_at = excluded.fetched_at, tools_json = excluded.tools_json
            """,
            new { serverId = entry.ServerId, fetchedAt = entry.FetchedAt.ToString("O", CultureInfo.InvariantCulture), toolsJson = entry.ToolsJson },
            cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<ToolCacheEntry?> GetToolCacheAsync(string serverId, CancellationToken ct = default)
    {
        await using var conn = await _db.OpenAsync(ct).ConfigureAwait(false);
        var row = await conn.QuerySingleOrDefaultAsync<ToolCacheRow>(new CommandDefinition(
            "SELECT server_id, fetched_at, tools_json FROM tool_cache WHERE server_id = @serverId",
            new { serverId }, cancellationToken: ct)).ConfigureAwait(false);
        if (row is null) return null;
        return new ToolCacheEntry { ServerId = row.ServerId, FetchedAt = ParseTime(row.FetchedAt), ToolsJson = row.ToolsJson };
    }

    // ---------- helpers ----------

    private static List<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonDefaults.Compact) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static DateTimeOffset ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return DateTimeOffset.MinValue;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : DateTimeOffset.MinValue;
    }

    private sealed class ServerRow
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Transport { get; set; } = "stdio";
        public string Command { get; set; } = string.Empty;
        public string ArgsJson { get; set; } = "[]";
        public string Cwd { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string HeadersJson { get; set; } = "[]";
        public long Enabled { get; set; }
        public string ToolAllowJson { get; set; } = "[]";
        public string ToolDenyJson { get; set; } = "[]";
        public string CreatedAt { get; set; } = string.Empty;
        public string UpdatedAt { get; set; } = string.Empty;
    }

    private sealed class EnvRow
    {
        public string ServerId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string ValueEncrypted { get; set; } = string.Empty;
        public long IsSecret { get; set; }
    }

    private sealed class RiskRow
    {
        public string ServerId { get; set; } = string.Empty;
        public string Tag { get; set; } = string.Empty;
    }

    private sealed class SnapshotRow
    {
        public long Id { get; set; }
        public string CreatedAt { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public long ServerCount { get; set; }
        public string PayloadJson { get; set; } = "{}";
        public long PayloadSize { get; set; }
    }

    private sealed class ValidationRunRow
    {
        public long Id { get; set; }
        public string StartedAt { get; set; } = string.Empty;
        public string FinishedAt { get; set; } = string.Empty;
        public long Total { get; set; }
        public long OkCount { get; set; }
        public long FailedCount { get; set; }
        public long DurationMs { get; set; }
    }

    private sealed class ValidationItemRow
    {
        public long Id { get; set; }
        public long RunId { get; set; }
        public string ServerId { get; set; } = string.Empty;
        public string ServerName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public long LatencyMs { get; set; }
        public long ToolCount { get; set; }
        public string StderrExcerpt { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string CompletedAt { get; set; } = string.Empty;
    }

    private sealed class ToolCacheRow
    {
        public string ServerId { get; set; } = string.Empty;
        public string FetchedAt { get; set; } = string.Empty;
        public string ToolsJson { get; set; } = "[]";
    }
}
