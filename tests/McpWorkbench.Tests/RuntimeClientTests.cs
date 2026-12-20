using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpWorkbench.Core;
using McpWorkbench.Runtime;

namespace McpWorkbench.Tests;

public class RuntimeClientTests
{
    private static string ToolText(System.Text.Json.JsonElement result) =>
        result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;

    [Fact]
    public async Task Stdio_client_handshakes_lists_tools_and_calls_tools()
    {
        var server = TestServers.Mock("mock", "normal", new[]
        {
            new ConfigEntry("MOCK_STDERR_START", "1"),
            new ConfigEntry("MOCK_PAGINATE", "1")
        });
        var frames = new List<ProtocolFrame>();
        await using var client = McpClient.Create(server);
        client.Frame += f => { lock (frames) frames.Add(f); };
        await client.StartAsync();
        Assert.NotNull(client.ProcessId);

        var init = await client.InitializeAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("2025-06-18", init.ProtocolVersion);
        Assert.Equal("mock-mcp-server", init.ServerName);

        var tools = await client.ListToolsAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(6, tools.Count); // 分页两页合并
        Assert.Contains(tools, t => t.Name == "echo");
        Assert.Contains("text", tools.Single(t => t.Name == "echo").BuildArgumentsTemplate());

        var echo = await client.CallToolAsync("echo", JsonNode.Parse("{\"text\":\"hello\"}"), TimeSpan.FromSeconds(20));
        Assert.Equal("echo: hello", ToolText(echo));
        Assert.False(echo.GetProperty("isError").GetBoolean());

        var add = await client.CallToolAsync("add", JsonNode.Parse("{\"a\":2,\"b\":3.5}"), TimeSpan.FromSeconds(20));
        Assert.Equal("5.5", ToolText(add));

        var fail = await client.CallToolAsync("fail", null, TimeSpan.FromSeconds(20));
        Assert.True(fail.GetProperty("isError").GetBoolean());

        var who = await client.CallToolAsync("whoami", null, TimeSpan.FromSeconds(20));
        var whoJson = JsonNode.Parse(ToolText(who))!;
        Assert.Equal(client.ProcessId!.Value, whoJson["pid"]!.GetValue<int>());

        lock (frames)
        {
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ClientToServer && f.Text.Contains("\"method\":\"tools/call\""));
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ServerToClient && f.Text.Contains("echo: hello"));
            Assert.DoesNotContain(frames, f => f.Text.Contains("stderr:"));
        }
        // stderr 独立缓冲，不混入协议流
        Assert.Contains(client.GetStderrSnapshot(), l => l.Contains("mock-mcp-server boot"));
        Assert.Contains(client.GetStderrSnapshot(), l => l.Contains("echo handler received 5 chars"));

        var pid = client.ProcessId!.Value;
        await client.DisposeAsync();
        await TestUtil.WaitUntilAsync(() => !TestUtil.IsProcessAlive(pid), 3000);
    }

    [Fact]
    public async Task Stdio_client_timeout_sends_cancel_and_session_remains_usable()
    {
        var server = TestServers.Mock("mock", "normal");
        await using var client = McpClient.Create(server);
        await client.StartAsync();
        await client.InitializeAsync(TimeSpan.FromSeconds(20));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<McpTimeoutException>(() =>
            client.CallToolAsync("sleep", JsonNode.Parse("{\"ms\":5000}"), TimeSpan.FromMilliseconds(250)));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000);

        // 取消后同一会话仍可继续使用
        var echo = await client.CallToolAsync("echo", JsonNode.Parse("{\"text\":\"after-timeout\"}"), TimeSpan.FromSeconds(20));
        Assert.Equal("echo: after-timeout", ToolText(echo));
    }

    [Fact]
    public async Task Stdio_client_rpc_error_for_unknown_tool()
    {
        var server = TestServers.Mock("mock", "normal");
        await using var client = McpClient.Create(server);
        await client.StartAsync();
        await client.InitializeAsync(TimeSpan.FromSeconds(20));
        var ex = await Assert.ThrowsAsync<McpRpcException>(() =>
            client.CallToolAsync("no_such_tool", null, TimeSpan.FromSeconds(20)));
        Assert.Equal(-32602, ex.Code);
    }

    [Fact]
    public async Task Probe_classifies_all_four_statuses()
    {
        var probe = new McpServerProbe();

        var ok = await probe.ProbeAsync(TestServers.Mock("ok", "normal"), TimeSpan.FromSeconds(20));
        Assert.Equal(ValidationStatus.Ok, ok.Status);
        Assert.Equal(6, ok.ToolCount);
        Assert.True(ok.LatencyMs >= 0);

        var spawn = await probe.ProbeAsync(new ServerDefinition
        {
            Name = "missing",
            Transport = TransportKind.Stdio,
            Command = "mcpwb-no-such-executable-xyz",
            Args = { }
        }, TimeSpan.FromSeconds(20));
        Assert.Equal(ValidationStatus.SpawnFailed, spawn.Status);
        Assert.NotEmpty(spawn.Error);

        var failInit = await probe.ProbeAsync(TestServers.Mock("failinit", "fail-init"), TimeSpan.FromSeconds(20));
        Assert.Equal(ValidationStatus.HandshakeFailed, failInit.Status);

        var exitImmediately = await probe.ProbeAsync(TestServers.Mock("exit", "exit-immediately"), TimeSpan.FromSeconds(20));
        Assert.Equal(ValidationStatus.HandshakeFailed, exitImmediately.Status);

        var badJson = await probe.ProbeAsync(TestServers.Mock("badjson", "bad-json"), TimeSpan.FromSeconds(20));
        Assert.Equal(ValidationStatus.HandshakeFailed, badJson.Status);

        var sw = Stopwatch.StartNew();
        var hang = await probe.ProbeAsync(TestServers.Mock("hang", "hang"), TimeSpan.FromMilliseconds(700));
        Assert.Equal(ValidationStatus.Timeout, hang.Status);
        Assert.True(sw.ElapsedMilliseconds < 3000);

        var slowTools = await probe.ProbeAsync(TestServers.Mock("slowtools", "slow-tools"), TimeSpan.FromMilliseconds(700));
        Assert.Equal(ValidationStatus.Timeout, slowTools.Status);
    }

    [Fact]
    public async Task Probe_redacts_secret_values_from_stderr_excerpt()
    {
        const string secret = "SuperSecretProbeValue-5566";
        var server = TestServers.Mock("leaky", "normal", new[]
        {
            new ConfigEntry("MOCK_SECRET", secret, true),
            new ConfigEntry("MOCK_SECRET_STDERR", "1")
        });
        var probe = new McpServerProbe();
        var result = await probe.ProbeAsync(server, TimeSpan.FromSeconds(20));
        Assert.Equal(ValidationStatus.Ok, result.Status);
        Assert.Contains("••••", result.StderrExcerpt);
        Assert.DoesNotContain(secret, result.StderrExcerpt);
    }

    [Fact]
    public async Task Cmd_script_is_resolved_and_runs_through_cmd_exe()
    {
        using var temp = new TempDirectory("mcpwb-cmd");
        var script = Path.Combine(temp.Path, "hello script.cmd");
        await File.WriteAllTextAsync(script, "@echo off\r\necho CMD_OK %~1\r\nexit /b 0\r\n");
        var options = new ProcessLaunchOptions
        {
            Command = script,
            Args = new[] { "hello world" }
        };
        using var process = ManagedProcess.Start(options);
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("CMD_OK hello world", line);
        var exit = await process.Exited.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, exit);
    }

    [Fact]
    public void Command_line_quoting_matches_windows_rules()
    {
        Assert.Equal("plain", CommandResolver.QuoteArgument("plain"));
        Assert.Equal("\"\"", CommandResolver.QuoteArgument(""));
        Assert.Equal("\"a b\"", CommandResolver.QuoteArgument("a b"));
        Assert.Equal("\"a\\\"b\"", CommandResolver.QuoteArgument("a\"b"));
        Assert.Equal("\"C:\\Program Files\\app\\\\\"", CommandResolver.QuoteArgument("C:\\Program Files\\app\\"));
    }

    [Fact]
    public async Task ManagedProcess_dispose_terminates_process_tree()
    {
        using var temp = new TempDirectory("mcpwb-tree");
        var pidFile = Path.Combine(temp.Path, "pids.txt");
        var options = new ProcessLaunchOptions
        {
            Command = TestPaths.MockServerExe,
            Args = new[] { "--mode", "tree" },
            Env = new[] { new ConfigEntry("MOCK_PID_FILE", pidFile) }
        };
        var process = ManagedProcess.Start(options);
        await TestUtil.WaitUntilAsync(() => File.Exists(pidFile), 20000);
        var pids = ParsePidFile(await File.ReadAllTextAsync(pidFile));
        Assert.True(TestUtil.IsProcessAlive(pids.Parent));
        Assert.True(TestUtil.IsProcessAlive(pids.Child));
        Assert.Equal(pids.Parent, process.ProcessId);

        process.Dispose();
        await TestUtil.WaitUntilAsync(() => !TestUtil.IsProcessAlive(pids.Parent) && !TestUtil.IsProcessAlive(pids.Child), 3000);
    }

    [Fact]
    public async Task Killing_host_process_terminates_managed_tree_via_job_close()
    {
        using var temp = new TempDirectory("mcpwb-hostkill");
        var pidFile = Path.Combine(temp.Path, "pids.txt");
        var psi = new ProcessStartInfo
        {
            FileName = TestPaths.Require(TestPaths.TestHostExe),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--exe");
        psi.ArgumentList.Add(TestPaths.Require(TestPaths.MockServerExe));
        psi.ArgumentList.Add("--out");
        psi.ArgumentList.Add(pidFile);
        using var host = Process.Start(psi)!;
        var ready = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(ready);
        Assert.StartsWith("HOST_READY", ready);
        await TestUtil.WaitUntilAsync(() => File.Exists(pidFile), 20000);
        var pids = ParsePidFile(await File.ReadAllTextAsync(pidFile));
        Assert.True(TestUtil.IsProcessAlive(pids.Parent));
        Assert.True(TestUtil.IsProcessAlive(pids.Child));

        // 模拟任务管理器强制结束“工作台宿主”：不走任何托管清理逻辑
        host.Kill(entireProcessTree: false);
        host.WaitForExit(3000);

        await TestUtil.WaitUntilAsync(() => !TestUtil.IsProcessAlive(pids.Parent) && !TestUtil.IsProcessAlive(pids.Child), 3000);
        Assert.False(TestUtil.IsProcessAlive(pids.Parent));
        Assert.False(TestUtil.IsProcessAlive(pids.Child));
    }

    private static (int Parent, int Child) ParsePidFile(string text)
    {
        var dict = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('=', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => int.Parse(p[1].Trim()));
        return (dict["parent"], dict["child"]);
    }
}

public class SseTransportTests
{
    private sealed class LoopbackSseServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly SemaphoreSlim _sseGate = new(1, 1);
        private NetworkStream? _sseStream;
        private TcpClient? _sseClient;
        private int _toolCalls;

        public int Port { get; }
        public string Url => $"http://127.0.0.1:{Port}/sse";
        public int ToolCalls => Volatile.Read(ref _toolCalls);

        public LoopbackSseServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            var keepAlive = false;
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var request = await ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                    if (request is null) return;
                    if (request.Value.Method == "GET" && request.Value.Path == "/sse")
                    {
                        keepAlive = true;
                        _sseClient = client;
                        _sseStream = stream;
                        var headers = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: keep-alive\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), _cts.Token).ConfigureAwait(false);
                        await WriteSseAsync("endpoint", "/messages?sessionId=test-session").ConfigureAwait(false);
                        await Task.Delay(Timeout.Infinite, _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    if (request.Value.Method == "POST" && request.Value.Path.StartsWith("/messages", StringComparison.Ordinal))
                    {
                        var body = Encoding.UTF8.GetString(request.Value.Body);
                        var response = BuildJsonRpcResponse(body);
                        if (response is not null) await WriteSseAsync("message", response).ConfigureAwait(false);
                        var accepted = "HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(accepted), _cts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                        return;
                    }
                    var notFound = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(notFound), _cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // 测试服务器：连接断开即忽略
            }
            finally
            {
                if (keepAlive)
                {
                    // using 已释放 client
                }
            }
        }

        private async Task WriteSseAsync(string eventName, string data)
        {
            await _sseGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                var stream = _sseStream ?? throw new InvalidOperationException("SSE stream not ready");
                var payload = $"event: {eventName}\ndata: {data}\n\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(payload), _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _sseGate.Release();
            }
        }

        private string? BuildJsonRpcResponse(string body)
        {
            var obj = JsonNode.Parse(body) as JsonObject;
            if (obj is null) return null;
            var method = obj["method"]?.GetValue<string>();
            var id = obj["id"];
            if (id is null || method is null) return null;
            object result;
            switch (method)
            {
                case "initialize":
                    var requested = obj["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
                    result = new
                    {
                        protocolVersion = requested,
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "sse-mock-server", version = "0.1.0" }
                    };
                    break;
                case "tools/list":
                    result = new
                    {
                        tools = new object[]
                        {
                            new { name = "echo", description = "Echo text", inputSchema = new { type = "object", properties = new { text = new { type = "string" } } } },
                            new { name = "add", description = "Add", inputSchema = new { type = "object", properties = new { a = new { type = "number" }, b = new { type = "number" } } } }
                        }
                    };
                    break;
                case "tools/call":
                    Interlocked.Increment(ref _toolCalls);
                    var tool = obj["params"]?["name"]?.GetValue<string>() ?? "";
                    var text = tool == "echo" ? "sse: " + (obj["params"]?["arguments"]?["text"]?.GetValue<string>() ?? "") : "unknown";
                    result = new { content = new object[] { new { type = "text", text } }, isError = false };
                    break;
                default:
                    result = new { };
                    break;
            }
            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = JsonSerializer.SerializeToNode(result)
            };
            return response.ToJsonString();
        }

        private static async Task<(string Method, string Path, byte[] Body)?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new List<byte>();
            var single = new byte[1];
            while (buffer.Count < 64 * 1024)
            {
                var read = await stream.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (read == 0) return null;
                buffer.Add(single[0]);
                var n = buffer.Count;
                if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n') break;
            }
            var headerText = Encoding.ASCII.GetString(buffer.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;
            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return null;
            var contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                var idx = line.IndexOf(':');
                if (idx > 0 && line[..idx].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line[(idx + 1)..].Trim(), out contentLength);
            }
            var body = new byte[contentLength];
            var offset = 0;
            while (offset < contentLength)
            {
                var read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (read == 0) break;
                offset += read;
            }
            return (parts[0], parts[1], body);
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch { /* 忽略 */ }
            try { _listener.Stop(); } catch { /* 忽略 */ }
            try { _sseClient?.Close(); } catch { /* 忽略 */ }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { /* 忽略 */ }
            _cts.Dispose();
            _sseGate.Dispose();
        }
    }

    [Fact]
    public async Task Sse_client_uses_endpoint_post_and_message_events()
    {
        await using var server = new LoopbackSseServer();
        var definition = TestServers.Sse("sse-mock", server.Url, new ConfigEntry("X-Custom", "yes"));
        var frames = new List<ProtocolFrame>();
        await using var client = McpClient.Create(definition);
        client.Frame += f => { lock (frames) frames.Add(f); };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.StartAsync(cts.Token);
        var init = await client.InitializeAsync(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal("sse-mock-server", init.ServerName);

        var tools = await client.ListToolsAsync(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal(2, tools.Count);
        var result = await client.CallToolAsync("echo", JsonNode.Parse("{\"text\":\"via-sse\"}"), TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal("sse: via-sse", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(1, server.ToolCalls);

        lock (frames)
        {
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.Info && f.Note == "SSE endpoint" && f.Text.Contains("/messages?sessionId=test-session"));
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ClientToServer && f.Text.Contains("tools/call"));
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ServerToClient && f.Text.Contains("sse: via-sse"));
        }
    }
}
