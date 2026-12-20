using System.Text.Json.Nodes;
using McpWorkbench.Core;

namespace McpWorkbench.Tests;

public class ImportTests
{
    [Fact]
    public void Parse_mcpServers_schema_marks_secrets_and_transport()
    {
        var json = """
        {
          "mcpServers": {
            "fs": {"command": "npx", "args": ["-y", "server-fs", "C:\\data"], "env": {"API_KEY": "sk-123", "MODE": "ro"}},
            "remote": {"url": "https://example.test/sse", "headers": {"Authorization": "Bearer abc"}},
            "disabled": {"command": "node", "args": ["x.js"], "disabled": true}
          }
        }
        """;
        var result = ImportParser.Parse(json);
        Assert.Equal("mcpServers", result.Format);
        Assert.Equal(3, result.Servers.Count);
        var fs = result.Servers.Single(s => s.Name == "fs");
        Assert.Equal(TransportKind.Stdio, fs.Transport);
        Assert.True(fs.Env.Single(e => e.Key == "API_KEY").IsSecret);
        Assert.False(fs.Env.Single(e => e.Key == "MODE").IsSecret);
        Assert.Equal(RiskLevel.High, fs.Risk.Level);
        var remote = result.Servers.Single(s => s.Name == "remote");
        Assert.Equal(TransportKind.Sse, remote.Transport);
        Assert.True(remote.Headers.Single().IsSecret);
        Assert.False(result.Servers.Single(s => s.Name == "disabled").Enabled);
    }

    [Fact]
    public void Parse_servers_schema_with_type_including_streamable_http()
    {
        var json = """
        {
          "servers": {
            "local": {"type": "stdio", "command": "node", "args": ["a.js"]},
            "sse": {"type": "sse", "url": "http://localhost:3000/sse"},
            "http": {"type": "http", "url": "http://localhost:3000/mcp", "headers": {"Authorization": "Bearer t"}}
          }
        }
        """;
        var result = ImportParser.Parse(json);
        Assert.Equal("servers", result.Format);
        Assert.Equal(3, result.Servers.Count);
        Assert.Empty(result.Errors);
        Assert.Equal(TransportKind.Sse, result.Servers.Single(s => s.Name == "sse").Transport);
        var http = result.Servers.Single(s => s.Name == "http");
        Assert.Equal(TransportKind.StreamableHttp, http.Transport);
        Assert.Equal("http://localhost:3000/mcp", http.Url);
        Assert.True(http.Headers.Single().IsSecret);
        Assert.Contains(RiskTag.NetworkAccess, http.Risk.Tags);
        Assert.Equal(RiskLevel.High, http.Risk.Level);
    }

    [Fact]
    public void Parse_infers_remote_transport_from_url_shape()
    {
        var json = """
        {
          "mcpServers": {
            "modern": {"url": "https://example.test/mcp"},
            "legacy": {"url": "https://example.test/sse"},
            "explicit": {"type": "streamable-http", "url": "https://example.test/mcp2"}
          }
        }
        """;
        var result = ImportParser.Parse(json);
        Assert.Equal(3, result.Servers.Count);
        Assert.Equal(TransportKind.StreamableHttp, result.Servers.Single(s => s.Name == "modern").Transport);
        Assert.Equal(TransportKind.Sse, result.Servers.Single(s => s.Name == "legacy").Transport);
        Assert.Equal(TransportKind.StreamableHttp, result.Servers.Single(s => s.Name == "explicit").Transport);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Parse_accepts_comments_and_rejects_invalid()
    {
        var json = """
        {
          // host config with comments
          "mcpServers": { "a": {"command": "node", "args": ["x.js"],}, },
        }
        """;
        var parsed = ImportParser.Parse(json);
        Assert.Single(parsed.Servers);
        var bad = ImportParser.Parse("{not json");
        Assert.Empty(bad.Servers);
        Assert.NotEmpty(bad.Errors);
        Assert.NotEmpty(ImportParser.Parse("{\"foo\":{}}").Errors);
    }

    [Fact]
    public void Planner_and_resolver_handle_overwrite_skip_rename()
    {
        var existing = new List<ServerDefinition>
        {
            new() { Id = "id-existing", Name = "github", Command = "old", Enabled = true, ToolDenyList = { "delete_repo" } }
        };
        var drafts = new List<DraftServer>
        {
            new() { Name = "github", Command = "new-cmd" },
            new() { Name = "fresh", Command = "node", Args = { "x.js" } }
        };
        var plan = ImportPlanner.BuildPlan(drafts, existing);
        Assert.True(plan[0].Conflict);
        Assert.Equal("id-existing", plan[0].ExistingServerId);
        Assert.False(plan[1].Conflict);
        Assert.Equal("github-2", plan[0].RenameSuggestion);

        plan[0].Action = ConflictAction.Rename;
        plan[0].RenameSuggestion = plan[0].RenameSuggestion;
        var now = DateTimeOffset.Now;
        var resolved = ImportPlanner.ResolveServers(plan, existing, now);
        Assert.Equal(2, resolved.Count);
        Assert.Equal("github-2", resolved[0].Name);
        Assert.Equal("fresh", resolved[1].Name);
        Assert.NotEqual("id-existing", resolved[0].Id);

        plan[0].Action = ConflictAction.Overwrite;
        var overwritten = ImportPlanner.ResolveServers(plan, existing, now);
        Assert.Equal("id-existing", overwritten[0].Id);
        Assert.Equal("new-cmd", overwritten[0].Command);
        Assert.Contains("delete_repo", overwritten[0].ToolDenyList);

        plan[0].Action = ConflictAction.Skip;
        var skipped = ImportPlanner.ResolveServers(plan, existing, now);
        Assert.Single(skipped);
        Assert.Equal("fresh", skipped[0].Name);
    }

    [Fact]
    public void Adapters_emit_host_specific_schema_and_wrappers()
    {
        var server = new ServerDefinition
        {
            Id = "srv-1",
            Name = "fs",
            Transport = TransportKind.Stdio,
            Command = "node",
            Args = { "server.js" },
            Env = { new ConfigEntry("TOKEN", "secret", true), new ConfigEntry("MODE", "dev") },
            Cwd = "C:\\work",
            Enabled = true
        };
        server.Normalize();
        var options = new ExportOptions { Mode = ExportMode.Compat, BridgeCommandPath = "C:\\app\\mcpwb-bridge.exe" };
        var warnings = new List<string>();

        var vscode = HostAdapterRegistry.Get(HostType.VSCode).BuildDocument(new JsonObject { ["inputs"] = new JsonArray() }, new[] { server }, options, warnings);
        Assert.Equal("servers", HostAdapterRegistry.Get(HostType.VSCode).RootKey);
        Assert.NotNull(vscode["inputs"]);
        var vsEntry = vscode["servers"]!["fs"]!.AsObject();
        Assert.Equal("stdio", vsEntry["type"]!.GetValue<string>());
        Assert.Equal("node", vsEntry["command"]!.GetValue<string>());
        Assert.Equal("secret", vsEntry["env"]!["TOKEN"]!.GetValue<string>());

        var claude = HostAdapterRegistry.Get(HostType.ClaudeDesktop).BuildDocument(null, new[] { server }, options, warnings);
        var claudeEntry = claude["mcpServers"]!["fs"]!.AsObject();
        Assert.Null(claudeEntry["type"]);
        Assert.Equal("C:\\work", claudeEntry["cwd"]!.GetValue<string>());

        var cursor = HostAdapterRegistry.Get(HostType.Cursor).BuildDocument(null, new[] { server }, options, warnings);
        Assert.Equal("stdio", cursor["mcpServers"]!["fs"]!["type"]!.GetValue<string>());

        var sse = TestServers.Sse("remote", "https://example.test/sse", new ConfigEntry("Authorization", "Bearer x", true));
        var windsurf = HostAdapterRegistry.Get(HostType.Windsurf).BuildDocument(null, new[] { sse }, options, warnings);
        var wsEntry = windsurf["mcpServers"]!["remote"]!.AsObject();
        Assert.Equal("https://example.test/sse", wsEntry["serverUrl"]!.GetValue<string>());
        Assert.Null(wsEntry["url"]);
        Assert.Null(wsEntry["type"]);

        // Streamable HTTP 远程服务在各宿主的 schema：VS Code / Cursor 写 type=http，Claude / Windsurf 仅写地址
        var http = TestServers.StreamableHttp("remote-http", "https://example.test/mcp", new ConfigEntry("Authorization", "Bearer y", true));
        http.Normalize();
        var vsHttp = HostAdapterRegistry.Get(HostType.VSCode).BuildDocument(null, new[] { http }, options, new List<string>());
        var vsHttpEntry = vsHttp["servers"]!["remote-http"]!.AsObject();
        Assert.Equal("http", vsHttpEntry["type"]!.GetValue<string>());
        Assert.Equal("https://example.test/mcp", vsHttpEntry["url"]!.GetValue<string>());
        Assert.Equal("Bearer y", vsHttpEntry["headers"]!["Authorization"]!.GetValue<string>());

        var cursorHttp = HostAdapterRegistry.Get(HostType.Cursor).BuildDocument(null, new[] { http }, options, new List<string>());
        Assert.Equal("http", cursorHttp["mcpServers"]!["remote-http"]!["type"]!.GetValue<string>());

        var claudeHttp = HostAdapterRegistry.Get(HostType.ClaudeDesktop).BuildDocument(null, new[] { http }, options, new List<string>());
        var claudeHttpEntry = claudeHttp["mcpServers"]!["remote-http"]!.AsObject();
        Assert.Null(claudeHttpEntry["type"]);
        Assert.Equal("https://example.test/mcp", claudeHttpEntry["url"]!.GetValue<string>());
        Assert.Null(claudeHttpEntry["command"]);

        var wsHttp = HostAdapterRegistry.Get(HostType.Windsurf).BuildDocument(null, new[] { http }, options, new List<string>());
        var wsHttpEntry = wsHttp["mcpServers"]!["remote-http"]!.AsObject();
        Assert.Equal("https://example.test/mcp", wsHttpEntry["serverUrl"]!.GetValue<string>());
        Assert.Null(wsHttpEntry["url"]);
        Assert.Null(wsHttpEntry["type"]);

        var managedHttpWarnings = new List<string>();
        var managedHttp = HostAdapterRegistry.Get(HostType.ClaudeDesktop).BuildDocument(null, new[] { http }, new ExportOptions { Mode = ExportMode.Managed, BridgeCommandPath = "C:////app////mcpwb-bridge.exe" }, managedHttpWarnings);
        Assert.Equal("https://example.test/mcp", managedHttp["mcpServers"]!["remote-http"]!["url"]!.GetValue<string>());
        Assert.DoesNotContain(managedHttpWarnings, w => w.Contains("mcpwb-bridge.exe"));
        Assert.Contains(managedHttpWarnings, w => w.Contains("Streamable HTTP") && w.Contains("托管模式"));

        var managedOptions = new ExportOptions { Mode = ExportMode.Managed, BridgeCommandPath = "C:\\app\\mcpwb-bridge.exe" };
        var managed = HostAdapterRegistry.Get(HostType.ClaudeDesktop).BuildDocument(null, new[] { server }, managedOptions, warnings);
        var managedEntry = managed["mcpServers"]!["fs"]!.AsObject();
        Assert.Equal("C:\\app\\mcpwb-bridge.exe", managedEntry["command"]!.GetValue<string>());
        Assert.Equal("--server", managedEntry["args"]![0]!.GetValue<string>());
        Assert.Equal("srv-1", managedEntry["args"]![1]!.GetValue<string>());
        Assert.Null(managedEntry["env"]);
        Assert.Null(managedEntry["cwd"]);
        var serialized = managed.ToJsonString();
        Assert.DoesNotContain("secret", serialized);
    }

    [Fact]
    public void Scanner_discovers_known_hosts_read_only()
    {
        using var temp = new TempDirectory("mcpwb-scan");
        var user = Path.Combine(temp.Path, "user");
        var appData = Path.Combine(temp.Path, "appdata");
        var workspace = Path.Combine(temp.Path, "ws");
        Directory.CreateDirectory(Path.Combine(appData, "Claude"));
        Directory.CreateDirectory(Path.Combine(user, ".cursor"));
        File.WriteAllText(Path.Combine(appData, "Claude", "claude_desktop_config.json"), "{\"mcpServers\":{\"a\":{\"command\":\"node\",\"args\":[\"x.js\"]}}}");
        File.WriteAllText(Path.Combine(user, ".cursor", "mcp.json"), "{\"mcpServers\":{\"b\":{\"url\":\"http://localhost:1/sse\"}}}");
        var files = HostPathScanner.Discover(workspace, user, appData);
        Assert.Contains(files, f => f.Host == HostType.ClaudeDesktop && f.Exists && f.ServerCount == 1);
        Assert.Contains(files, f => f.Host == HostType.Cursor && f.Scope == "user" && f.Exists && f.ServerCount == 1);
        Assert.Contains(files, f => f.Host == HostType.Cursor && f.Scope == "workspace" && !f.Exists);
        Assert.Contains(files, f => f.Host == HostType.VSCode && f.Scope == "workspace" && !f.Exists);
        Assert.Contains(files, f => f.Host == HostType.Windsurf && !f.Exists);
        Assert.False(File.Exists(Path.Combine(workspace, ".vscode", "mcp.json")));
    }

    [Fact]
    public void TextDiff_produces_hunks_for_changes_and_empty_for_identical()
    {
        Assert.Empty(TextDiff.Unified("a\nb\n", "a\nb\n"));
        var diff = TextDiff.Unified("a\nb\nc\n", "a\nB\nc\n");
        Assert.Contains(diff, d => d.Kind == "hunk");
        Assert.Contains(diff, d => d.Kind == "del" && d.Text.Contains("b"));
        Assert.Contains(diff, d => d.Kind == "add" && d.Text.Contains("B"));
        Assert.Contains(diff, d => d.Kind == "ctx" && d.Text.Contains("a"));
    }
}
