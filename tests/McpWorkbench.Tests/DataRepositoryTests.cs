using System.Text;
using System.Text.Json;
using Dapper;
using McpWorkbench.Core;
using McpWorkbench.Data;

namespace McpWorkbench.Tests;

public class DataRepositoryTests
{
    private static async Task<string> ReadAllTextSharedAsync(string path)
    {
        if (!File.Exists(path)) return string.Empty;
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task Migrations_create_all_tables_and_are_idempotent()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        await ws.Db.InitializeAsync();
        await using var conn = await ws.Db.OpenAsync();
        var tables = (await conn.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type='table'")).ToHashSet();
        foreach (var expected in new[] { "servers", "server_env", "server_risks", "snapshots", "export_targets", "validation_runs", "validation_items", "tool_cache", "audit_logs", "app_settings", "schema_migrations" })
            Assert.Contains(expected, tables);
        var count = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM schema_migrations");
        Assert.Equal(1, count);
        var journal = await conn.ExecuteScalarAsync<string>("PRAGMA journal_mode");
        Assert.Equal("wal", journal.ToLowerInvariant());
    }

    [Fact]
    public async Task Server_roundtrip_encrypts_secrets_at_rest()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        const string secret = "ghp_SUPER_SECRET_TOKEN_987654321";
        const string headerSecret = "Bearer HEADER_SECRET_123456";
        var server = new ServerDefinition
        {
            Name = "github",
            Description = "GitHub MCP",
            Transport = TransportKind.Stdio,
            Command = "npx",
            Args = { "-y", "@modelcontextprotocol/server-github" },
            Cwd = "C:\\work",
            Env = { new ConfigEntry("GITHUB_TOKEN", secret, true), new ConfigEntry("MODE", "readonly") },
            ToolAllowList = { "search" },
            ToolDenyList = { "delete_repo" },
            RiskTags = { RiskTag.LocalCommand, RiskTag.SecretEnv, RiskTag.FileAccess }
        };
        server.Normalize();
        await ws.Repo.UpsertServerAsync(server);

        var loaded = await ws.Repo.GetServerAsync(server.Id);
        Assert.NotNull(loaded);
        Assert.Equal("github", loaded!.Name);
        Assert.Equal(server.Args, loaded.Args);
        Assert.Equal(secret, loaded.Env.Single(e => e.Key == "GITHUB_TOKEN").Value);
        Assert.True(loaded.Env.Single(e => e.Key == "GITHUB_TOKEN").IsSecret);
        Assert.Equal("readonly", loaded.Env.Single(e => e.Key == "MODE").Value);
        Assert.Equal(new[] { "delete_repo" }, loaded.ToolDenyList);
        Assert.Contains(RiskTag.SecretEnv, loaded.RiskTags);

        var sse = TestServers.Sse("remote", "https://example.test/sse", new ConfigEntry("Authorization", headerSecret, true));
        sse.Headers[0].IsSecret = true;
        await ws.Repo.UpsertServerAsync(sse);
        var loadedSse = await ws.Repo.GetServerAsync(sse.Id);
        Assert.Equal(headerSecret, loadedSse!.Headers.Single().Value);

        foreach (var file in new[] { ws.Paths.DatabasePath, ws.Paths.DatabasePath + "-wal" })
        {
            var text = await ReadAllTextSharedAsync(file);
            Assert.DoesNotContain(secret, text);
            Assert.DoesNotContain(headerSecret, text);
            Assert.DoesNotContain("ghp_SUPER", text);
        }
    }

    [Fact]
    public async Task Dpapi_protector_roundtrip_and_randomized()
    {
        var p = new DpapiSecretProtector();
        var c1 = p.Protect("my-secret-value");
        var c2 = p.Protect("my-secret-value");
        Assert.NotEqual("my-secret-value", c1);
        Assert.NotEqual(c1, c2);
        Assert.Equal("my-secret-value", p.Unprotect(c1));
        Assert.Equal("", p.Unprotect(""));
        Assert.ThrowsAny<Exception>(() => p.Unprotect("not-base64!!"));
    }

    [Fact]
    public async Task Server_service_requires_confirmation_for_high_risk_enable_and_audits()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var high = TestServers.Mock("mock-high", "normal");
        ws.Confirmation.Result = false;
        await Assert.ThrowsAsync<RiskConfirmationDeniedException>(() => ws.Servers.SaveAsync(high));
        Assert.Empty(await ws.Repo.GetAllServersAsync());
        Assert.Single(ws.Confirmation.Requests);
        Assert.Equal("enable", ws.Confirmation.Requests[0].Operation);

        ws.Confirmation.Result = true;
        var saved = await ws.Servers.SaveAsync(high);
        Assert.True(saved.Enabled);
        var audits = await ws.AuditRepo.QueryAsync();
        Assert.Contains(audits, a => a.Event == AuditEvents.ServerHighRiskConfirmed);
        Assert.Contains(audits, a => a.Event == AuditEvents.ServerCreated);

        await ws.Servers.SetEnabledAsync(saved.Id, false);
        var confirmCount = ws.Confirmation.Requests.Count;
        await ws.Servers.SetEnabledAsync(saved.Id, true);
        Assert.Equal(confirmCount + 1, ws.Confirmation.Requests.Count);
        Assert.True((await ws.Repo.GetServerAsync(saved.Id))!.Enabled);

        // 已启用的高风险服务再次保存不会重复弹确认
        await ws.Servers.SaveAsync(saved);
        Assert.Equal(confirmCount + 1, ws.Confirmation.Requests.Count);
    }

    [Fact]
    public async Task Server_service_delete_creates_snapshot_and_unique_name_validation()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var low = TestServers.LowRiskStdio("low");
        var saved = await ws.Servers.SaveAsync(low);
        var duplicate = TestServers.LowRiskStdio("LOW");
        await Assert.ThrowsAsync<WorkbenchValidationException>(() => ws.Servers.SaveAsync(duplicate));

        await ws.Servers.DeleteAsync(saved.Id);
        Assert.Null(await ws.Repo.GetServerAsync(saved.Id));
        var snaps = await ws.Repo.GetSnapshotsAsync();
        Assert.Single(snaps);
        Assert.Contains("删除前自动快照", snaps[0].Note);
        var audit = await ws.AuditRepo.QueryAsync();
        Assert.Contains(audit, a => a.Event == AuditEvents.ServerDeleted);
    }

    [Fact]
    public async Task Snapshot_rollback_restores_full_state_and_snapshots_keep_ciphertext()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        const string secret = "snapshot-secret-XYZ-7788";
        var a = TestServers.Mock("alpha", "normal", new[] { new ConfigEntry("MOCK_SECRET", secret, true) });
        ws.Confirmation.Result = true;
        await ws.Servers.SaveAsync(a);
        var b = TestServers.LowRiskStdio("beta", "node", "b.js");
        await ws.Servers.SaveAsync(b);

        var snap = await ws.Snapshots.CreateAsync("baseline");
        await using (var conn = await ws.Db.OpenAsync())
        {
            var payload = await conn.ExecuteScalarAsync<string>("SELECT payload_json FROM snapshots WHERE id = @id", new { id = snap.Id });
            Assert.NotNull(payload);
            Assert.DoesNotContain(secret, payload!);
        }

        // 修改并新增
        b.Description = "changed";
        b.Args.Add("--flag");
        await ws.Servers.SaveAsync(b);
        await ws.Servers.SaveAsync(TestServers.LowRiskStdio("gamma"));
        await ws.Servers.DeleteAsync(a.Id);

        var latest = await ws.Snapshots.CreateAsync("after changes");
        var diff = await ws.Snapshots.DiffAsync(snap.Id, latest.Id);
        Assert.True(diff.HasChanges);
        Assert.Contains(diff.Added, c => c.NewName == "gamma");
        Assert.Contains(diff.Removed, c => c.OldName == "alpha");
        var modified = diff.Modified.Single(c => c.NewName == "beta");
        Assert.Contains(modified.Fields, f => f.Field == "描述" && f.OldValue == "" && f.NewValue == "changed");
        Assert.Contains(modified.Fields, f => f.Field == "参数");

        var rollback = await ws.Snapshots.RollbackAsync(snap.Id);
        Assert.Equal(snap.Id, rollback.Target.Id);
        Assert.Contains("回滚前自动快照", rollback.PreRollback.Note);
        Assert.Equal(2, rollback.RestoredCount);

        var restored = await ws.Repo.GetAllServersAsync();
        Assert.Equal(new[] { "alpha", "beta" }, restored.Select(s => s.Name).OrderBy(x => x));
        Assert.Equal("", restored.Single(s => s.Name == "beta").Description);
        Assert.DoesNotContain("--flag", restored.Single(s => s.Name == "beta").Args);
        Assert.Equal(secret, restored.Single(s => s.Name == "alpha").Env.Single().Value);
        Assert.Equal(a.Id, restored.Single(s => s.Name == "alpha").Id);

        var preSnap = await ws.Repo.GetSnapshotAsync(rollback.PreRollback.Id);
        Assert.NotNull(preSnap);
        var baselineSnap = await ws.Repo.GetSnapshotAsync(snap.Id);
        var preDiff = SnapshotService.Diff(baselineSnap!, preSnap!, ws.Protector);
        Assert.Contains(preDiff.Added, c => c.NewName == "gamma");
        Assert.Contains(preDiff.Removed, c => c.OldName == "alpha");
    }

    [Fact]
    public async Task Snapshot_diff_masks_secret_values()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var server = TestServers.LowRiskStdio("secret-server", "node", "s.js");
        server.Env.Add(new ConfigEntry("API_TOKEN", "old-secret-AAAA1111", true));
        await ws.Repo.UpsertServerAsync(server);
        var s1 = await ws.Snapshots.CreateAsync("one");
        server.Env[0].Value = "new-secret-BBBB2222";
        server.Normalize();
        await ws.Repo.UpsertServerAsync(server);
        var s2 = await ws.Snapshots.CreateAsync("two");
        var diff = await ws.Snapshots.DiffAsync(s1.Id, s2.Id);
        var field = diff.Modified.Single().Fields.Single(f => f.Field.Contains("API_TOKEN"));
        Assert.True(field.IsSecret);
        Assert.Equal("••••1111", field.OldValue);
        Assert.Equal("••••2222", field.NewValue);
        Assert.DoesNotContain("old-secret", field.OldValue);
        Assert.DoesNotContain("new-secret", field.NewValue);
    }

    [Fact]
    public async Task Export_targets_settings_audit_and_tool_cache()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var target = new ExportTarget { Id = "t1", Host = HostType.VSCode, Path = "C:\\tmp\\mcp.json", Scope = "workspace", Managed = true, Enabled = true };
        await ws.ExportTargets.UpsertExportTargetAsync(target);
        var loaded = await ws.ExportTargets.GetExportTargetAsync("t1");
        Assert.NotNull(loaded);
        Assert.Equal(HostType.VSCode, loaded!.Host);
        Assert.True(loaded.Managed);
        target.Managed = false;
        await ws.ExportTargets.UpsertExportTargetAsync(target);
        Assert.False((await ws.ExportTargets.GetExportTargetAsync("t1"))!.Managed);
        await ws.ExportTargets.DeleteExportTargetAsync("t1");
        Assert.Null(await ws.ExportTargets.GetExportTargetAsync("t1"));

        var settings = new SettingsService(new SettingsStore(ws.Db));
        var defaults = await settings.LoadAsync();
        Assert.Equal(15, defaults.RequestTimeoutSeconds);
        Assert.Equal("dots_tail", defaults.MaskStyle);
        await settings.SaveAsync(new WorkbenchSettings { RequestTimeoutSeconds = 33, ValidationTimeoutSeconds = 7, MaskStyle = "tail_only" });
        var saved = await settings.LoadAsync();
        Assert.Equal(33, saved.RequestTimeoutSeconds);
        Assert.Equal(7, saved.ValidationTimeoutSeconds);
        Assert.Equal("tail_only", saved.MaskStyle);

        await ws.AuditRepo.WriteAsync(new AuditEntry { Event = "unit.test", Level = "warn", ServerId = "s1", DetailJson = "{\"name\":\"x\"}" });
        await ws.AuditRepo.WriteAsync(new AuditEntry { Event = "unit.other", Level = "info", DetailJson = "{}" });
        var warns = await ws.AuditRepo.QueryAsync(level: "warn");
        Assert.Single(warns);
        Assert.Equal("unit.test", warns[0].Event);
        var search = await ws.AuditRepo.QueryAsync(search: "other");
        Assert.Single(search);

        await ws.Repo.UpsertServerAsync(TestServers.LowRiskStdio("s1", "node", "x.js") is var seed ? WithId(seed, "s1") : null!);
        var cache = new ToolCacheEntry { ServerId = "s1", FetchedAt = DateTimeOffset.Now, ToolsJson = "[{\"name\":\"echo\"}]" };
        await ws.Repo.SaveToolCacheAsync(cache);
        Assert.Equal(cache.ToolsJson, (await ws.Repo.GetToolCacheAsync("s1"))!.ToolsJson);
    }

    private static ServerDefinition WithId(ServerDefinition server, string id)
    {
        server.Id = id;
        return server;
    }

    [Fact]
    public async Task Jsonl_export_audit_sink_roundtrip()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        await ws.ExportAudit.WriteAsync(new AuditEntry { Event = AuditEvents.ExportCompleted, Level = "info", DetailJson = "{\"outputPath\":\"C:\\\\x\"}" });
        await ws.ExportAudit.WriteAsync(new AuditEntry { Event = AuditEvents.ExportHighRiskDenied, Level = "warn", DetailJson = "{}" });
        var entries = await ws.ExportAudit.ReadRecentAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal(AuditEvents.ExportHighRiskDenied, entries[0].Event);
        Assert.All(entries, e => Assert.Equal("export", e.Source));
    }
}
