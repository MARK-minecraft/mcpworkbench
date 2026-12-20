using System.Text.Json;
using McpWorkbench.Core;

namespace McpWorkbench.Tests;

public sealed class FeatureTests
{
    [Fact]
    public void Template_catalog_is_complete_and_produces_disabled_servers()
    {
        var templates = ServerTemplateCatalog.All;
        Assert.True(templates.Count >= 8);
        Assert.Equal(templates.Count, templates.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(templates.Count, templates.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var template in templates)
        {
            Assert.False(string.IsNullOrWhiteSpace(template.Description));
            Assert.False(string.IsNullOrWhiteSpace(template.Category));
            if (template.Transport == TransportKind.Stdio)
                Assert.False(string.IsNullOrWhiteSpace(template.Command));
            else
                Assert.StartsWith("https://", template.Url);

            var a = template.CreateServer();
            var b = template.CreateServer("custom-name");
            Assert.False(a.Enabled);
            Assert.Equal(template.Transport, a.Transport);
            Assert.Equal(template.Name, a.Name);
            Assert.Equal("custom-name", b.Name);
            Assert.NotEqual(a.Id, b.Id);
            Assert.NotSame(a.Args, b.Args);
            Assert.Equal(a.RiskLevelForTest(), RiskEngine.Assess(a).Level);
        }
    }

    [Fact]
    public void Template_lookup_is_case_insensitive()
    {
        Assert.NotNull(ServerTemplateCatalog.Find("FILESYSTEM"));
        Assert.Null(ServerTemplateCatalog.Find("does-not-exist"));
    }

    [Fact]
    public void Command_line_parser_handles_quotes_paths_and_escapes()
    {
        Assert.True(CommandLineParser.TryParse(
            "npx -y @modelcontextprotocol/server-filesystem \"C:\\Program Files\\My Docs\"",
            out var command, out var args, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Equal("npx", command);
        Assert.Equal(new[] { "-y", "@modelcontextprotocol/server-filesystem", "C:\\Program Files\\My Docs" }, args);

        Assert.True(CommandLineParser.TryParse(
            "\"C:\\Program Files\\nodejs\\node.exe\" server.js --flag",
            out command, out args, out _));
        Assert.Equal("C:\\Program Files\\nodejs\\node.exe", command);
        Assert.Equal(new[] { "server.js", "--flag" }, args);

        Assert.True(CommandLineParser.TryParse("tool --msg \"say \\\"hi\\\" now\"", out _, out args, out _));
        Assert.Equal(new[] { "--msg", "say \"hi\" now" }, args);

        Assert.True(CommandLineParser.TryParse("tool \"\" tail", out _, out args, out _));
        Assert.Equal(new[] { string.Empty, "tail" }, args);
    }

    [Fact]
    public void Command_line_parser_reports_invalid_input()
    {
        Assert.False(CommandLineParser.TryParse("   ", out _, out _, out var error));
        Assert.Contains("不能为空", error);
        Assert.False(CommandLineParser.TryParse("tool \"unclosed", out _, out _, out error));
        Assert.Contains("引号", error);
        Assert.False(CommandLineParser.TryParse("\"\" arg", out _, out _, out error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Command_line_creates_new_disabled_stdio_draft()
    {
        var draft = CommandLineParser.ToServerDraft(null,
            "npx -y @modelcontextprotocol/server-memory --flag \"C:\\Data Dir\"", out var error);
        Assert.Equal(string.Empty, error);
        Assert.NotNull(draft);
        Assert.Equal("npx", draft!.Name);
        Assert.Equal(TransportKind.Stdio, draft.Transport);
        Assert.Equal("npx", draft.Command);
        Assert.Equal(new[] { "-y", "@modelcontextprotocol/server-memory", "--flag", "C:\\Data Dir" }, draft.Args);
        Assert.False(draft.Enabled);
        Assert.NotEmpty(draft.RiskTags);

        var named = CommandLineParser.ToServerDraft("My Memory", "uvx mcp-server-memory", out _);
        Assert.NotNull(named);
        Assert.Equal("My Memory", named!.Name);
        Assert.Equal("uvx", named.Command);
        Assert.Equal(new[] { "mcp-server-memory" }, named.Args);
        Assert.NotEqual(draft.Id, named.Id);

        Assert.Null(CommandLineParser.ToServerDraft("x", "bad \"quote", out var badError));
        Assert.NotEmpty(badError);
    }

    [Fact]
    public async Task Diagnostics_report_is_redacted_and_complete()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        await ws.Servers.SaveAsync(new ServerDefinition
        {
            Name = "alpha",
            Description = "local",
            Transport = TransportKind.Stdio,
            Command = @"C:\top-secret\folder\node.exe",
            Args = new List<string> { "--token-file", @"C:\top-secret\folder\args.txt" },
            Env = new List<ConfigEntry> { new("API_TOKEN", "TOPSECRET-VALUE-123456", true), new("PLAIN", "visible-value", false) },
            Enabled = true
        });
        await ws.Servers.SaveAsync(new ServerDefinition
        {
            Name = "bravo",
            Transport = TransportKind.StreamableHttp,
            Url = "https://secret-host.example/mcp?key=TOPSECRET-URL-KEY",
            Headers = new List<ConfigEntry> { new("Authorization", "Bearer TOPSECRET-HEADER-789", true) },
            Enabled = false
        });
        await ws.ExportTargets.UpsertExportTargetAsync(new ExportTarget
        {
            Host = HostType.Cursor,
            Path = @"C:\Users\tester\.cursor\mcp.json",
            Enabled = true
        });

        var svc = new DiagnosticsService(ws.Repo, ws.ExportTargets, ws.Paths);
        var json = await svc.BuildJsonAsync("9.9.9");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("mcpwb-diagnostics/1", root.GetProperty("schema").GetString());
        Assert.Equal("9.9.9", root.GetProperty("appVersion").GetString());
        var summary = root.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("totalServers").GetInt32());
        Assert.Equal(1, summary.GetProperty("enabledServers").GetInt32());
        Assert.Equal(1, summary.GetProperty("byTransport").GetProperty("stdio").GetInt32());
        Assert.Equal(1, summary.GetProperty("byTransport").GetProperty("streamable-http").GetInt32());
        Assert.Equal(1, summary.GetProperty("exportTargetCount").GetInt32());
        Assert.Equal(2, root.GetProperty("servers").GetArrayLength());
        var alpha = root.GetProperty("servers").EnumerateArray().First(s => s.GetProperty("name").GetString() == "alpha");
        Assert.Equal("stdio", alpha.GetProperty("transport").GetString());
        Assert.Equal(1, alpha.GetProperty("secretEnvCount").GetInt32());
        Assert.Equal(2, alpha.GetProperty("envCount").GetInt32());

        Assert.DoesNotContain("TOPSECRET", json);
        Assert.DoesNotContain("top-secret", json);
        Assert.DoesNotContain("secret-host.example", json);
        Assert.DoesNotContain("Authorization", json);
        Assert.DoesNotContain("API_TOKEN", json);

        var outDir = new TempDirectory("mcpwb-diag");
        try
        {
            var outPath = Path.Combine(outDir.Path, "report.json");
            var written = await svc.ExportAsync(outPath, "9.9.9");
            Assert.Equal(Path.GetFullPath(outPath), written);
            Assert.Contains("mcpwb-diagnostics/1", await File.ReadAllTextAsync(written));
        }
        finally
        {
            outDir.Dispose();
        }
    }

    [Fact]
    public async Task Settings_round_trip_language_and_validate()
    {
        var store = new MemorySettingsStore();
        var svc = new SettingsService(store);
        var defaults = await svc.LoadAsync();
        Assert.Equal(Localization.SystemDefault, defaults.Language);

        await svc.SaveAsync(new WorkbenchSettings { Language = Localization.English, UpdateFeedUrl = "https://example.com/updates.json" });
        Assert.Equal(Localization.English, (await svc.LoadAsync()).Language);

        await svc.SaveAsync(new WorkbenchSettings { Language = Localization.ChineseSimplified });
        Assert.Equal(Localization.ChineseSimplified, (await svc.LoadAsync()).Language);

        // 非法语言回退为跟随系统而不是报错
        await svc.SaveAsync(new WorkbenchSettings { Language = "xx-YY" });
        Assert.Equal(Localization.SystemDefault, (await svc.LoadAsync()).Language);
    }

    [Fact]
    public void English_catalog_translates_exact_and_templates()
    {
        var previous = Localization.Current;
        try
        {
            Localization.SetLanguage(Localization.ChineseSimplified);
            Assert.Equal("设置", Localization.Translate("设置"));
            Assert.Equal(string.Empty, Localization.Translate(null));

            Localization.SetLanguage(Localization.English);
            Assert.Equal("Settings", Localization.Translate("设置"));
            Assert.Equal("Save Settings", Localization.Translate("保存设置"));
            Assert.Equal("Agent Board", Localization.Translate("Agent 看板"));
            Assert.Equal("Waiting approval: Bash", Localization.Translate("等待确认：Bash"));
            Assert.Equal("Tool calls 3", Localization.Translate("工具调用 3"));
            Assert.Equal("Session s-1 · Updated 10:20:30", Localization.Translate("会话 s-1 · 更新 10:20:30"));
            Assert.Equal("Hooks receiver: listening · 127.0.0.1:47821", Localization.Translate("Hooks 接收端口：监听中 · 127.0.0.1:47821"));
            // 纯英文与未知中文原样返回
            Assert.Equal("MCP", Localization.Translate("MCP"));
            Assert.Equal("未知中文文案", Localization.Translate("未知中文文案"));
        }
        finally
        {
            Localization.SetLanguage(previous);
        }
    }

    private sealed class MemorySettingsStore : ISettingsStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(_values.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) { _values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_values));
    }
}

internal static class ServerTestExtensions
{
    public static RiskLevel RiskLevelForTest(this ServerDefinition server) => RiskEngine.Assess(server).Level;
}
