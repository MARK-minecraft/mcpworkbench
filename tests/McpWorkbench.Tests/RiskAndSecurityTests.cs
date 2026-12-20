using McpWorkbench.Core;
using McpWorkbench.Data;

namespace McpWorkbench.Tests;

public class RiskAndSecurityTests
{
    [Fact]
    public void Risk_local_plus_file_path_is_high()
    {
        var server = TestServers.LowRiskStdio("fs", "npx", "-y", "@modelcontextprotocol/server-filesystem", @"C:\Users\demo\docs");
        var risk = RiskEngine.Assess(server);
        Assert.Contains(RiskTag.LocalCommand, risk.Tags);
        Assert.Contains(RiskTag.FileAccess, risk.Tags);
        Assert.Equal(RiskLevel.High, risk.Level);
        Assert.Equal(3, risk.Score);
    }

    [Fact]
    public void Risk_secret_env_is_medium_and_network_marks_sse()
    {
        var server = new ServerDefinition
        {
            Name = "remote",
            Transport = TransportKind.Stdio,
            Command = "node",
            Args = { "server.js" },
            Env = { new ConfigEntry("GITHUB_TOKEN", "abc", true) }
        };
        var risk = RiskEngine.Assess(server);
        Assert.Contains(RiskTag.SecretEnv, risk.Tags);
        Assert.Equal(RiskLevel.Medium, risk.Level);

        var sse = TestServers.Sse("sse", "https://example.test/sse");
        var sseRisk = RiskEngine.Assess(sse);
        Assert.Contains(RiskTag.NetworkAccess, sseRisk.Tags);
        Assert.Equal(RiskLevel.Low, sseRisk.Level);

        sse.Headers.Add(new ConfigEntry("Authorization", "Bearer x", true));
        var sseRisk2 = RiskEngine.Assess(sse);
        Assert.Contains(RiskTag.NetworkAccess, sseRisk2.Tags);
        Assert.Contains(RiskTag.SecretEnv, sseRisk2.Tags);
        Assert.Equal(RiskLevel.High, sseRisk2.Level);
    }

    [Fact]
    public void Risk_streamable_http_is_network_and_secret_header_raises_to_high()
    {
        var server = TestServers.StreamableHttp("remote", "https://example.test/mcp");
        var risk = RiskEngine.Assess(server);
        Assert.Contains(RiskTag.NetworkAccess, risk.Tags);
        Assert.DoesNotContain(RiskTag.LocalCommand, risk.Tags);
        Assert.Equal(RiskLevel.Low, risk.Level);
        Assert.Contains(risk.Reasons, r => r.Contains("Streamable HTTP"));

        server.Headers.Add(new ConfigEntry("Authorization", "Bearer remote", true));
        var riskWithSecret = RiskEngine.Assess(server);
        Assert.Contains(RiskTag.NetworkAccess, riskWithSecret.Tags);
        Assert.Contains(RiskTag.SecretEnv, riskWithSecret.Tags);
        Assert.Equal(RiskLevel.High, riskWithSecret.Level);
    }

    [Fact]
    public void Risk_network_env_and_cwd_detection()
    {
        var envServer = new ServerDefinition
        {
            Name = "proxy",
            Transport = TransportKind.Stdio,
            Command = "node",
            Args = { "server.js" },
            Env = { new ConfigEntry("HTTPS_PROXY", "http://127.0.0.1:7890"), new ConfigEntry("OPENAI_BASE_URL", "http://x") }
        };
        var risk = RiskEngine.Assess(envServer);
        Assert.Contains(RiskTag.NetworkAccess, risk.Tags);
        Assert.DoesNotContain(RiskTag.FileAccess, risk.Tags);

        var cwdServer = TestServers.LowRiskStdio("cwd", "node", "server.js");
        cwdServer.Cwd = "D:\\work";
        Assert.Contains(RiskTag.FileAccess, RiskEngine.Assess(cwdServer).Tags);
    }

    [Fact]
    public void Risk_plain_node_server_is_low()
    {
        var server = TestServers.LowRiskStdio("plain", "node", "server.js");
        var risk = RiskEngine.Assess(server);
        Assert.Equal(new[] { RiskTag.LocalCommand }, risk.Tags);
        Assert.Equal(RiskLevel.Low, risk.Level);
    }

    [Theory]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("OPENAI_API_KEY", true)]
    [InlineData("my_secret", true)]
    [InlineData("DB_PASSWORD", true)]
    [InlineData("HTTP_PROXY", false)]
    [InlineData("NODE_ENV", false)]
    [InlineData("KEYBOARD_LAYOUT", false)]
    [InlineData("accessKey", true)]
    public void Secret_key_heuristics(string key, bool expected) => Assert.Equal(expected, SecretHeuristics.IsSecretKey(key));

    [Fact]
    public void Masking_formats()
    {
        Assert.Equal("••••efgh", Masking.DotsAndTail("abcdefgh"));
        Assert.Equal("efgh", Masking.TailOnly("abcdefgh"));
        Assert.Equal("••••", Masking.DotsAndTail("abc"));
        Assert.Equal("••••", Masking.TailOnly("abc"));
        Assert.Equal("••••efgh", Masking.Format("abcdefgh", "dots_tail"));
        Assert.Equal("efgh", Masking.Format("abcdefgh", "tail_only"));
    }

    [Fact]
    public void Redaction_scrubs_all_secret_occurrences()
    {
        var text = "line1 secret-ONE and secret-TWO and secret-ONE again";
        var scrubbed = Redaction.Scrub(text, new[] { "secret-ONE", "secret-TWO" });
        Assert.DoesNotContain("secret-ONE", scrubbed);
        Assert.DoesNotContain("secret-TWO", scrubbed);
        Assert.Contains("••••", scrubbed);
    }

    [Fact]
    public void ConfigCodec_encrypts_and_decrypts_entries()
    {
        var protector = new PassthroughProtector();
        var entries = new List<ConfigEntry> { new("TOKEN", "plain-value", true), new("MODE", "dev") };
        var json = ConfigCodec.EncryptToJson(entries, protector);
        Assert.DoesNotContain("plain-value", json);
        var back = ConfigCodec.DecryptFromJson(json, protector);
        Assert.Equal("plain-value", back.Single(e => e.Key == "TOKEN").Value);
        Assert.True(back.Single(e => e.Key == "TOKEN").IsSecret);
        Assert.Equal("dev", back.Single(e => e.Key == "MODE").Value);
    }
}
