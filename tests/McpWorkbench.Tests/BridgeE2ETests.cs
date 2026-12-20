using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using McpWorkbench.Core;

namespace McpWorkbench.Tests;

public class BridgeE2ETests
{
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Bridge_proxies_protocol_enforces_policy_audits_and_kills_tree_on_termination()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        const string secret = "BridgeSuperSecret-1234-ABCD";
        var server = new ServerDefinition
        {
            Name = "mock-bridge",
            Description = "bridge e2e",
            Transport = TransportKind.Stdio,
            Command = TestPaths.Require(TestPaths.MockServerExe),
            Args = { "--mode", "normal" },
            Env =
            {
                new ConfigEntry("MOCK_SECRET", secret, true),
                new ConfigEntry("MOCK_SECRET_STDERR", "1"),
                new ConfigEntry("MOCK_STDERR_START", "1")
            },
            Enabled = true,
            ToolAllowList = { "echo", "spawn_child" },
            ToolDenyList = { "fail" }
        };
        ws.Confirmation.Result = true;
        var saved = await ws.Servers.SaveAsync(server);
        Assert.Contains(ws.Confirmation.Requests, r => r.Operation == "enable");

        var psi = new ProcessStartInfo
        {
            FileName = TestPaths.Require(TestPaths.BridgeExe),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        psi.ArgumentList.Add("--server");
        psi.ArgumentList.Add(saved.Id);
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(ws.Temp.Path);

        using var bridge = Process.Start(psi)!;
        var stdin = new StreamWriter(bridge.StandardInput.BaseStream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        var stdout = bridge.StandardOutput;
        var outputLines = new List<string>();
        var stderrTask = bridge.StandardError.ReadToEndAsync();
        try
        {
            async Task SendAsync(JsonObject message)
            {
                var line = message.ToJsonString();
                await stdin.WriteLineAsync(line);
            }

            async Task<JsonObject> ReadResponseAsync()
            {
                var line = await stdout.ReadLineAsync().WaitAsync(IoTimeout);
                Assert.NotNull(line);
                lock (outputLines) outputLines.Add(line!);
                return JsonNode.Parse(line!)!.AsObject();
            }

            // initialize
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "bridge-test", ["version"] = "1.0" }
                }
            });
            var init = await ReadResponseAsync();
            Assert.Equal(1, init["id"]!.GetValue<int>());
            Assert.Equal("2025-06-18", init["result"]!["protocolVersion"]!.GetValue<string>());

            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });

            // tools/list 原样透传
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list", ["params"] = new JsonObject() });
            var list = await ReadResponseAsync();
            Assert.Equal(6, list["result"]!["tools"]!.AsArray().Count);

            // allowlist 内工具正常调用，参数包含机密明文也不进入审计/日志
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "echo", ["arguments"] = new JsonObject { ["text"] = secret } }
            });
            var echo = await ReadResponseAsync();
            Assert.Equal($"echo: {secret}", echo["result"]!["content"]![0]!["text"]!.GetValue<string>());

            // deny 名单优先
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 4,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "fail", ["arguments"] = new JsonObject() }
            });
            var denied = await ReadResponseAsync();
            Assert.Equal(-32003, denied["error"]!["code"]!.GetValue<int>());
            Assert.Contains("denied", denied["error"]!["message"]!.GetValue<string>());

            // 不在 allow 名单的 whoami 也被拒绝
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 5,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "whoami", ["arguments"] = new JsonObject() }
            });
            var deniedAllow = await ReadResponseAsync();
            Assert.Equal(-32003, deniedAllow["error"]!["code"]!.GetValue<int>());

            // 审计落库（允许审计在响应转发后极短时间完成）
            await TestUtil.WaitUntilAsync(async () =>
            {
                var all = await ws.AuditRepo.QueryAsync(limit: 200);
                return all.Any(a => a.Event == AuditEvents.BridgeHandshake) &&
                       all.Any(a => a.Event == AuditEvents.BridgeToolCall && a.DetailJson.Contains("\"echo\"")) &&
                       all.Any(a => a.Event == AuditEvents.BridgeToolResult && a.DetailJson.Contains("\"echo\"")) &&
                       all.Count(a => a.Event == AuditEvents.BridgeToolDenied) >= 2;
            }, 15000);

            var audits = await ws.AuditRepo.QueryAsync(limit: 200);
            Assert.Contains(audits, a => a.Event == AuditEvents.BridgeStart);
            var handshake = audits.Single(a => a.Event == AuditEvents.BridgeHandshake);
            Assert.Contains("\"ok\":true", handshake.DetailJson);
            Assert.Contains("2025-06-18", handshake.DetailJson);
            Assert.DoesNotContain(audits, a => a.Event == AuditEvents.BridgeToolCall && a.DetailJson.Contains("\"fail\""));
            Assert.Contains(audits, a => a.Event == AuditEvents.BridgeToolDenied && a.DetailJson.Contains("\"reason\":\"deny_list\""));
            Assert.Contains(audits, a => a.Event == AuditEvents.BridgeToolDenied && a.DetailJson.Contains("\"reason\":\"not_in_allow_list\""));

            // 启动子进程树并记录 pid
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 6,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "spawn_child", ["arguments"] = new JsonObject() }
            });
            var spawn = await ReadResponseAsync();
            var pids = JsonNode.Parse(spawn["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            var mockPid = pids["parent"]!.GetValue<int>();
            var childPid = pids["child"]!.GetValue<int>();
            Assert.True(TestUtil.IsProcessAlive(mockPid), "mock server should be alive");
            Assert.True(TestUtil.IsProcessAlive(childPid), "grandchild should be alive");

            // stderr 独立落盘并脱敏（桥接进程持有写句柄，读取需共享读写）
            static string ReadShared(string path)
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    return reader.ReadToEnd();
                }
                catch (IOException) { return string.Empty; }
            }
            var stderrPath = Path.Combine(ws.Paths.BridgeLogDir, $"{saved.Id}.stderr.log");
            await TestUtil.WaitUntilAsync(() => File.Exists(stderrPath) && ReadShared(stderrPath).Contains("leaked MOCK_SECRET="), 15000);
            var stderrText = ReadShared(stderrPath);
            Assert.Contains("••••", stderrText);
            Assert.DoesNotContain(secret, stderrText);
            Assert.Contains("mock-mcp-server boot", stderrText);

            // 协议流中不能混入 stderr
            lock (outputLines)
            {
                Assert.All(outputLines, l => Assert.DoesNotContain("stderr:", l));
            }

            // 强制终止桥接进程：Job 句柄由内核关闭，真实服务与其子进程应在 3 秒内全部消失
            bridge.Kill(entireProcessTree: false);
            bridge.WaitForExit(3000);
            await TestUtil.WaitUntilAsync(() => !TestUtil.IsProcessAlive(mockPid) && !TestUtil.IsProcessAlive(childPid), 3000);
            Assert.False(TestUtil.IsProcessAlive(mockPid));
            Assert.False(TestUtil.IsProcessAlive(childPid));

            // 主库、WAL、桥接日志与 stderr 文件中不出现机密明文
            await Task.Delay(100);
            foreach (var file in new[]
                     {
                         ws.Paths.DatabasePath, ws.Paths.DatabasePath + "-wal",
                         Path.Combine(ws.Paths.BridgeLogDir, $"{saved.Id}.log"),
                         stderrPath, ws.Paths.ExportAuditFile
                     })
            {
                if (!File.Exists(file)) continue;
                await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                var text = await reader.ReadToEndAsync();
                Assert.DoesNotContain(secret, text);
            }
        }
        finally
        {
            try { if (!bridge.HasExited) bridge.Kill(entireProcessTree: false); } catch { /* 忽略 */ }
            try { await bridge.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* 忽略 */ }
            try { stdin.Dispose(); } catch { /* 忽略 */ }
            try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { /* 忽略 */ }
        }
    }
}
