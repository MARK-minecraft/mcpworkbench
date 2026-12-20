using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using McpWorkbench.Core;

namespace McpWorkbench.Tests;

public class ExportServiceTests
{
    private static string Sha256File(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static async Task<string> AddTargetAsync(TestWorkspace ws, HostType host, string path, bool managed = false, bool enabled = true)
    {
        var target = new ExportTarget { Host = host, Path = path, Scope = "user", Managed = managed, Enabled = enabled };
        await ws.ExportTargets.UpsertExportTargetAsync(target);
        return target.Id;
    }

    private static ServerDefinition HighRiskServer(string secret = "new-secret-value-0001")
    {
        var server = new ServerDefinition
        {
            Name = "fs",
            Description = "filesystem",
            Transport = TransportKind.Stdio,
            Command = "node",
            Args = { "server.js", "--root", "C:\\data" },
            Env = { new ConfigEntry("TOKEN", secret, true), new ConfigEntry("MODE", "dev") },
            ToolAllowList = { "read_file" },
            ToolDenyList = { "write_file" }
        };
        server.Normalize();
        server.RiskTags = RiskEngine.Assess(server).Tags.ToList();
        return server;
    }

    [Fact]
    public async Task Export_is_atomic_idempotent_preserves_unknown_keys_and_does_not_touch_db()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var targetPath = Path.Combine(ws.Temp.Path, "host", "claude_desktop_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        const string oldSecret = "old-plain-secret-9999";
        await File.WriteAllTextAsync(targetPath, """
        {
          "theme": "dark",
          "mcpServers": {
            "fs": {"command": "old", "args": [], "env": {"TOKEN": "old-plain-secret-9999"}}
          }
        }
        """);
        var targetId = await AddTargetAsync(ws, HostType.ClaudeDesktop, targetPath);
        var server = HighRiskServer();
        ws.Confirmation.Result = true;
        await ws.Servers.SaveAsync(server);
        ws.Confirmation.Requests.Clear();

        var preview = await ws.Exports.PreviewAsync(targetId);
        Assert.True(preview.TargetExists);
        Assert.True(preview.HasChanges);
        Assert.True(preview.RequiresHighRiskConfirmation);
        Assert.Equal("fs", preview.HighRiskServers.Single().ServerName);
        Assert.DoesNotContain(oldSecret, preview.MaskedOldText);
        Assert.DoesNotContain(oldSecret, preview.MaskedNewText);
        Assert.DoesNotContain("new-secret-value-0001", preview.MaskedNewText);
        Assert.Contains("••••0001", preview.MaskedNewText);
        Assert.Contains("••••9999", preview.MaskedOldText);
        Assert.Contains(preview.DiffLines, d => d.Kind == "add" && d.Text.Contains("node"));
        Assert.Empty(ws.Confirmation.Requests); // 预览不需要确认

        // 把此前写入的 WAL 全部落盘，保证基线哈希只反映导出前的稳定主库状态
        await using (var checkpointConn = await ws.Db.OpenAsync())
        await using (var checkpointCmd = checkpointConn.CreateCommand())
        {
            checkpointCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await checkpointCmd.ExecuteNonQueryAsync();
        }
        var dbHashBefore = Sha256File(ws.Paths.DatabasePath);
        var export1 = await ws.Exports.ExportAsync(targetId);
        Assert.False(export1.Skipped);
        Assert.True(export1.Changed);
        Assert.True(export1.HighRiskConfirmed);
        Assert.Single(ws.Confirmation.Requests);
        Assert.Equal("export", ws.Confirmation.Requests[0].Operation);
        Assert.NotNull(export1.BackupPath);
        Assert.True(File.Exists(export1.BackupPath!));
        Assert.Contains(oldSecret, await File.ReadAllTextAsync(export1.BackupPath!));
        Assert.Equal(dbHashBefore, Sha256File(ws.Paths.DatabasePath));
        Assert.Equal(export1.OutputPath, targetPath);

        var bytesAfterFirst = await File.ReadAllBytesAsync(targetPath);
        var json = JsonNode.Parse(Encoding.UTF8.GetString(bytesAfterFirst))!.AsObject();
        Assert.Equal("dark", json["theme"]!.GetValue<string>());
        var fs = json["mcpServers"]!["fs"]!.AsObject();
        Assert.Equal("node", fs["command"]!.GetValue<string>());
        Assert.Equal("new-secret-value-0001", fs["env"]!["TOKEN"]!.GetValue<string>());
        Assert.Equal("dev", fs["env"]!["MODE"]!.GetValue<string>());
        Assert.Null(fs["type"]);
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(targetPath)!), f => f.EndsWith(".tmp"));

        // 幂等：第二次导出不改变字节、不新增备份
        var backupDir = ws.Paths.ExportBackupDirectory(HostType.ClaudeDesktop);
        var backupsBefore = Directory.GetFiles(backupDir).Length;
        var export2 = await ws.Exports.ExportAsync(targetId);
        Assert.True(export2.Skipped);
        Assert.False(export2.Changed);
        Assert.Equal(bytesAfterFirst, await File.ReadAllBytesAsync(targetPath));
        Assert.Equal(backupsBefore, Directory.GetFiles(backupDir).Length);
        Assert.Equal(dbHashBefore, Sha256File(ws.Paths.DatabasePath));
        Assert.Equal(2, ws.Confirmation.Requests.Count); // 高风险导出每次都需要确认

        var auditText = await File.ReadAllTextAsync(ws.Paths.ExportAuditFile);
        Assert.Contains(AuditEvents.ExportHighRiskConfirmed, auditText);
        Assert.Contains(AuditEvents.ExportCompleted, auditText);
        Assert.Contains(AuditEvents.ExportSkipped, auditText);
        Assert.DoesNotContain(oldSecret, auditText);
        Assert.DoesNotContain("new-secret-value-0001", auditText);
        var audit = await ws.ExportAudit.ReadRecentAsync();
        Assert.Equal(AuditEvents.ExportSkipped, audit[0].Event);
    }

    [Fact]
    public async Task Export_denied_when_high_risk_confirmation_declined()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var targetPath = Path.Combine(ws.Temp.Path, "denied.json");
        const string original = "{\"keep\":true,\"mcpServers\":{}}";
        await File.WriteAllTextAsync(targetPath, original);
        var targetId = await AddTargetAsync(ws, HostType.ClaudeDesktop, targetPath);
        await ws.Servers.SaveAsync(HighRiskServer());
        ws.Confirmation.Requests.Clear();
        ws.Confirmation.Result = false;

        await Assert.ThrowsAsync<ExportCancelledException>(() => ws.Exports.ExportAsync(targetId));
        Assert.Equal(original, await File.ReadAllTextAsync(targetPath));
        var backupDir = ws.Paths.ExportBackupDirectory(HostType.ClaudeDesktop);
        Assert.True(!Directory.Exists(backupDir) || Directory.GetFiles(backupDir).Length == 0);
        var audit = await ws.ExportAudit.ReadRecentAsync();
        Assert.Contains(audit, a => a.Event == AuditEvents.ExportHighRiskDenied);
        Assert.DoesNotContain(audit, a => a.Event == AuditEvents.ExportCompleted);
    }

    [Fact]
    public async Task Export_rejects_disabled_target_and_invalid_existing_json()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        await ws.Repo.UpsertServerAsync(TestServers.LowRiskStdio("plain", "node", "x.js"));
        var disabledId = await AddTargetAsync(ws, HostType.Cursor, Path.Combine(ws.Temp.Path, "a.json"), enabled: false);
        await Assert.ThrowsAsync<ExportException>(() => ws.Exports.ExportAsync(disabledId));
        var preview = await ws.Exports.PreviewAsync(disabledId);
        Assert.False(preview.TargetEnabled);

        var badPath = Path.Combine(ws.Temp.Path, "bad.json");
        await File.WriteAllTextAsync(badPath, "{ not valid json");
        var badId = await AddTargetAsync(ws, HostType.Cursor, badPath);
        await Assert.ThrowsAsync<ExportException>(() => ws.Exports.PreviewAsync(badId));
        await Assert.ThrowsAsync<ExportException>(() => ws.Exports.ExportAsync(badId));
        Assert.Equal("{ not valid json", await File.ReadAllTextAsync(badPath));
    }

    [Fact]
    public async Task Managed_export_writes_wrapper_only_and_warns_for_sse()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var targetPath = Path.Combine(ws.Temp.Path, "cursor", "mcp.json");
        var targetId = await AddTargetAsync(ws, HostType.Cursor, targetPath, managed: true);
        var server = HighRiskServer("super-secret-managed-7777");
        server.Enabled = true;
        ws.Confirmation.Result = true;
        await ws.Servers.SaveAsync(server);
        await ws.Repo.UpsertServerAsync(TestServers.Sse("remote", "https://example.test/sse", new ConfigEntry("Authorization", "Bearer remote-secret-8888", true)));
        ws.Confirmation.Result = true;

        var preview = await ws.Exports.PreviewAsync(targetId);
        Assert.Contains(preview.Warnings, w => w.Contains("SSE"));
        Assert.DoesNotContain("super-secret-managed-7777", preview.MaskedNewText);
        Assert.DoesNotContain("remote-secret-8888", preview.MaskedNewText);

        var result = await ws.Exports.ExportAsync(targetId);
        Assert.True(result.HighRiskConfirmed);
        var text = await File.ReadAllTextAsync(targetPath);
        Assert.DoesNotContain("super-secret-managed-7777", text);
        var json = JsonNode.Parse(text)!.AsObject();
        var fs = json["mcpServers"]!["fs"]!.AsObject();
        Assert.Equal("stdio", fs["type"]!.GetValue<string>());
        Assert.Equal(ws.Exports.BridgePath, fs["command"]!.GetValue<string>());
        Assert.Equal("--server", fs["args"]![0]!.GetValue<string>());
        Assert.Equal(server.Id, fs["args"]![1]!.GetValue<string>());
        Assert.Null(fs["env"]);
        Assert.Null(fs["cwd"]);
        var remote = json["mcpServers"]!["remote"]!.AsObject();
        Assert.Equal("sse", remote["type"]!.GetValue<string>());
        Assert.Equal("https://example.test/sse", remote["url"]!.GetValue<string>());
        Assert.Equal("Bearer remote-secret-8888", remote["headers"]!["Authorization"]!.GetValue<string>());
    }

    [Fact]
    public async Task Export_uses_deterministic_bytes_and_no_temp_leftovers_for_all_hosts()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        await ws.Repo.UpsertServerAsync(TestServers.LowRiskStdio("zeta", "node", "z.js"));
        await ws.Repo.UpsertServerAsync(TestServers.LowRiskStdio("alpha", "node", "a.js"));
        foreach (var host in new[] { HostType.ClaudeDesktop, HostType.Cursor, HostType.VSCode, HostType.Windsurf })
        {
            var path = Path.Combine(ws.Temp.Path, host.ToKey(), "config.json");
            var id = await AddTargetAsync(ws, host, path);
            var r1 = await ws.Exports.ExportAsync(id);
            var first = await File.ReadAllBytesAsync(path);
            var r2 = await ws.Exports.ExportAsync(id);
            Assert.False(r1.Skipped);
            Assert.True(r2.Skipped);
            Assert.Equal(first, await File.ReadAllBytesAsync(path));
            var text = Encoding.UTF8.GetString(first);
            var rootKey = HostAdapterRegistry.Get(host).RootKey;
            var root = JsonNode.Parse(text)!.AsObject();
            var names = root[rootKey]!.AsObject().Select(p => p.Key).ToList();
            Assert.Equal(new[] { "alpha", "zeta" }, names);
            Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(path)!), f => f.Contains(".mcpwb-"));
        }
    }

    [Fact]
    public async Task Snapshot_rollback_then_export_matches_pre_rollback_bytes()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var server = TestServers.LowRiskStdio("plain", "node", "server.js");
        server.Env.Add(new ConfigEntry("MODE", "v1"));
        await ws.Servers.SaveAsync(server);
        var targetPath = Path.Combine(ws.Temp.Path, "snap", "claude.json");
        var targetId = await AddTargetAsync(ws, HostType.ClaudeDesktop, targetPath);

        // 1) 基线导出 A
        var exportA = await ws.Exports.ExportAsync(targetId);
        var bytesA = await File.ReadAllBytesAsync(targetPath);
        var snapshot = await ws.Snapshots.CreateAsync("baseline");
        Assert.False(exportA.Skipped);

        // 2) 修改后导出 B
        server.Args.Add("--changed");
        server.Env[0].Value = "v2";
        server.Description = "changed on disk";
        await ws.Servers.SaveAsync(server);
        await ws.Servers.SaveAsync(TestServers.LowRiskStdio("extra", "node", "extra.js"));
        await ws.Exports.ExportAsync(targetId);
        var bytesB = await File.ReadAllBytesAsync(targetPath);
        Assert.NotEqual(bytesA, bytesB);

        // 3) 回滚并重新导出，应与 A 逐字节一致
        var rollback = await ws.Snapshots.RollbackAsync(snapshot.Id);
        Assert.Equal(1, rollback.RestoredCount);
        var exportAfter = await ws.Exports.ExportAsync(targetId);
        Assert.False(exportAfter.Skipped);
        Assert.Equal(bytesA, await File.ReadAllBytesAsync(targetPath));
        Assert.Single(await ws.Repo.GetAllServersAsync());
    }
}
