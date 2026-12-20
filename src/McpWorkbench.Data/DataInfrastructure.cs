using System.Security.Cryptography;
using System.Text;
using Dapper;
using McpWorkbench.Core;
using Microsoft.Data.Sqlite;

namespace McpWorkbench.Data;

public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("McpWorkbench.secret.v1");

    public string Protect(string plaintext)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext ?? string.Empty);
        var protectedBytes = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public string Unprotect(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return string.Empty;
        var raw = Convert.FromBase64String(ciphertext);
        var plain = ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }
}

/// <summary>测试用可逆保护器，不用于生产。</summary>
public sealed class PassthroughProtector : ISecretProtector
{
    private readonly string _prefix;
    public PassthroughProtector(string prefix = "enc::") => _prefix = prefix;

    public string Protect(string plaintext) => _prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext ?? string.Empty));

    public string Unprotect(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return string.Empty;
        if (ciphertext.StartsWith(_prefix, StringComparison.Ordinal))
            return Encoding.UTF8.GetString(Convert.FromBase64String(ciphertext[_prefix.Length..]));
        throw new CryptographicException("不是本保护器生成的密文");
    }
}

public static class SqliteRetry
{
    public static async Task<T> ExecuteAsync<T>(Func<Task<T>> action, int attempts = 4)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (SqliteException ex) when (i < attempts - 1 && (ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6))
            {
                await Task.Delay(60 * (i + 1)).ConfigureAwait(false);
            }
        }
    }

    public static async Task ExecuteAsync(Func<Task> action, int attempts = 4)
    {
        await ExecuteAsync(async () => { await action().ConfigureAwait(false); return true; }, attempts).ConfigureAwait(false);
    }
}

public sealed class WorkbenchDatabase
{
    private readonly string _connectionString;

    public WorkspacePaths Paths { get; }
    public string DatabasePath => Paths.DatabasePath;

    static WorkbenchDatabase()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public WorkbenchDatabase(WorkspacePaths paths)
    {
        Paths = paths;
        paths.EnsureCreated();
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return connection;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await Migrator.MigrateAsync(connection, ct).ConfigureAwait(false);
    }
}

public static class Migrator
{
    private sealed record Migration(int Version, string Name, string Sql);

    private static readonly Migration[] Migrations =
    {
        new(1, "initial_schema", """
            CREATE TABLE IF NOT EXISTS servers (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                description TEXT NOT NULL DEFAULT '',
                transport TEXT NOT NULL DEFAULT 'stdio',
                command TEXT NOT NULL DEFAULT '',
                args_json TEXT NOT NULL DEFAULT '[]',
                cwd TEXT NOT NULL DEFAULT '',
                url TEXT NOT NULL DEFAULT '',
                headers_json TEXT NOT NULL DEFAULT '[]',
                enabled INTEGER NOT NULL DEFAULT 1,
                tool_allow_json TEXT NOT NULL DEFAULT '[]',
                tool_deny_json TEXT NOT NULL DEFAULT '[]',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS server_env (
                server_id TEXT NOT NULL REFERENCES servers(id) ON DELETE CASCADE,
                key TEXT NOT NULL,
                value_encrypted TEXT NOT NULL,
                is_secret INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (server_id, key)
            );

            CREATE TABLE IF NOT EXISTS server_risks (
                server_id TEXT NOT NULL REFERENCES servers(id) ON DELETE CASCADE,
                tag TEXT NOT NULL,
                PRIMARY KEY (server_id, tag)
            );

            CREATE TABLE IF NOT EXISTS snapshots (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                created_at TEXT NOT NULL,
                note TEXT NOT NULL DEFAULT '',
                server_count INTEGER NOT NULL DEFAULT 0,
                payload_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS export_targets (
                id TEXT PRIMARY KEY,
                host_type TEXT NOT NULL,
                path TEXT NOT NULL,
                scope TEXT NOT NULL DEFAULT 'user',
                managed INTEGER NOT NULL DEFAULT 0,
                enabled INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS validation_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                started_at TEXT NOT NULL,
                finished_at TEXT NOT NULL,
                total INTEGER NOT NULL,
                ok_count INTEGER NOT NULL,
                failed_count INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS validation_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                run_id INTEGER NOT NULL REFERENCES validation_runs(id) ON DELETE CASCADE,
                server_id TEXT NOT NULL,
                server_name TEXT NOT NULL,
                status TEXT NOT NULL,
                latency_ms INTEGER NOT NULL DEFAULT 0,
                tool_count INTEGER NOT NULL DEFAULT 0,
                stderr_excerpt TEXT NOT NULL DEFAULT '',
                error TEXT NOT NULL DEFAULT '',
                completed_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_validation_items_run ON validation_items(run_id);
            CREATE INDEX IF NOT EXISTS ix_validation_items_server ON validation_items(server_id, completed_at DESC);

            CREATE TABLE IF NOT EXISTS tool_cache (
                server_id TEXT PRIMARY KEY REFERENCES servers(id) ON DELETE CASCADE,
                fetched_at TEXT NOT NULL,
                tools_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                server_id TEXT NULL,
                event TEXT NOT NULL,
                level TEXT NOT NULL,
                detail_json TEXT NOT NULL DEFAULT '{}'
            );

            CREATE INDEX IF NOT EXISTS ix_audit_logs_ts ON audit_logs(ts DESC);

            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """)
    };

    public static async Task MigrateAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at TEXT NOT NULL);";
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var applied = (await connection.QueryAsync<int>("SELECT version FROM schema_migrations").ConfigureAwait(false)).ToHashSet();
        foreach (var migration in Migrations.OrderBy(m => m.Version))
        {
            if (applied.Contains(migration.Version)) continue;
            using var tx = connection.BeginTransaction();
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = migration.Sql;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            await using (var record = connection.CreateCommand())
            {
                record.Transaction = tx;
                record.CommandText = "INSERT INTO schema_migrations(version, name, applied_at) VALUES ($v, $n, $t); PRAGMA user_version = " + migration.Version + ";";
                record.Parameters.AddWithValue("$v", migration.Version);
                record.Parameters.AddWithValue("$n", migration.Name);
                record.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O"));
                await record.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            tx.Commit();
        }
    }
}
