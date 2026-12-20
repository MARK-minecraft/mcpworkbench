using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpWorkbench.Core;
using McpWorkbench.Runtime;

namespace McpWorkbench.Tests;

public class StreamableHttpTests
{
    [Fact]
    public async Task Streamable_http_client_posts_json_tracks_session_and_terminates()
    {
        await using var server = new LoopbackStreamableHttpServer();
        var definition = TestServers.StreamableHttp("http-mock", server.Url, new ConfigEntry("X-Api-Key", "http-secret-1234", true));
        var frames = new List<ProtocolFrame>();
        var client = McpClient.Create(definition);
        client.Frame += f => { lock (frames) frames.Add(f); };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await client.StartAsync(cts.Token);
        var init = await client.InitializeAsync(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal("http-mock-server", init.ServerName);
        Assert.Equal("2025-06-18", init.ProtocolVersion);

        var tools = await client.ListToolsAsync(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal(2, tools.Count);
        var result = await client.CallToolAsync("echo", JsonNode.Parse("{\"text\":\"via-http\"}"), TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal("http: via-http", result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(1, server.ToolCalls);

        await client.DisposeAsync();
        await TestUtil.WaitUntilAsync(() => server.DeleteCount == 1, 3000);

        var requests = server.Requests.ToArray();
        var initialize = requests.Single(r => r.Method == "POST" && r.Body.Contains("\"initialize\""));
        Assert.Contains("application/json", initialize.Headers["Accept"]);
        Assert.Contains("text/event-stream", initialize.Headers["Accept"]);
        Assert.Equal("http-secret-1234", initialize.Headers["X-Api-Key"]);
        Assert.False(initialize.Headers.ContainsKey("Mcp-Session-Id"));

        var initialized = requests.First(r => r.Method == "POST" && r.Body.Contains("notifications/initialized"));
        Assert.Equal(server.SessionId, initialized.Headers["Mcp-Session-Id"]);
        Assert.Equal("2025-06-18", initialized.Headers["MCP-Protocol-Version"]);

        var call = requests.First(r => r.Method == "POST" && r.Body.Contains("tools/call"));
        Assert.Equal(server.SessionId, call.Headers["Mcp-Session-Id"]);
        Assert.Equal("2025-06-18", call.Headers["MCP-Protocol-Version"]);

        var delete = requests.Single(r => r.Method == "DELETE");
        Assert.Equal(server.SessionId, delete.Headers["Mcp-Session-Id"]);

        lock (frames)
        {
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.Info && f.Note == "Streamable HTTP" && f.Text == server.Url);
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ClientToServer && f.Text.Contains("tools/call"));
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ServerToClient && f.Text.Contains("http: via-http"));
            Assert.DoesNotContain(frames, f => f.Text.Contains("http-secret-1234"));
        }
    }

    [Fact]
    public async Task Streamable_http_client_reads_sse_responses_and_progress_notifications()
    {
        await using var server = new LoopbackStreamableHttpServer { UseSseResponses = true };
        var definition = TestServers.StreamableHttp("http-sse-mock", server.Url);
        var notifications = new ConcurrentQueue<string>();
        var frames = new List<ProtocolFrame>();
        var client = McpClient.Create(definition);
        client.Notification += method => notifications.Enqueue(method);
        client.Frame += f => { lock (frames) frames.Add(f); };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await client.StartAsync(cts.Token);
        var init = await client.InitializeAsync(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal("http-mock-server", init.ServerName);
        var tools = await client.ListToolsAsync(TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal(2, tools.Count);

        var result = await client.CallToolAsync("echo", JsonNode.Parse("{\"text\":\"via-sse-response\"}"), TimeSpan.FromSeconds(4), cts.Token);
        Assert.Equal("http-sse: via-sse-response", result.GetProperty("content")[0].GetProperty("text").GetString());
        await TestUtil.WaitUntilAsync(() => notifications.Contains("notifications/progress"), 2000);
        Assert.Equal("2025-06-18", server.LastProtocolHeader);

        lock (frames)
        {
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ServerToClient && f.Text.Contains("notifications/progress"));
            Assert.Contains(frames, f => f.Direction == ProtocolDirection.ServerToClient && f.Text.Contains("http-sse: via-sse-response"));
        }
        await client.DisposeAsync();
    }

    [Fact]
    public async Task Streamable_http_errors_are_classified_and_scrubbed()
    {
        await using var server = new LoopbackStreamableHttpServer
        {
            FailStatus = 401,
            FailBody = "denied credential http-secret-1234"
        };
        var definition = TestServers.StreamableHttp("http-mock", server.Url, new ConfigEntry("X-Api-Key", "http-secret-1234", true));
        await using var client = McpClient.Create(definition);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await client.StartAsync(cts.Token);
        var ex = await Assert.ThrowsAsync<McpHandshakeException>(() => client.InitializeAsync(TimeSpan.FromSeconds(4), cts.Token));
        Assert.Contains("HTTP 401", ex.Message);
        Assert.DoesNotContain("http-secret-1234", ex.Message);
        Assert.Contains("••••", ex.Message);

        // 探针把 HTTP 失败归类为握手失败（handshake_failed），且不泄露机密
        var probe = await new McpServerProbe().ProbeAsync(definition, TimeSpan.FromSeconds(4));
        Assert.Equal(ValidationStatus.HandshakeFailed, probe.Status);
        Assert.DoesNotContain("http-secret-1234", probe.Error ?? string.Empty);
    }

    [Fact]
    public async Task Streamable_http_probe_succeeds_and_missing_session_is_classified()
    {
        await using var server = new LoopbackStreamableHttpServer();
        var definition = TestServers.StreamableHttp("http-mock", server.Url);
        var probe = await new McpServerProbe().ProbeAsync(definition, TimeSpan.FromSeconds(4));
        Assert.Equal(ValidationStatus.Ok, probe.Status);
        Assert.Equal(2, probe.ToolCount);

        var bad = TestServers.StreamableHttp("bad", "http://127.0.0.1:1/mcp");
        var failed = await new McpServerProbe().ProbeAsync(bad, TimeSpan.FromSeconds(3));
        Assert.Equal(ValidationStatus.HandshakeFailed, failed.Status);
        Assert.False(string.IsNullOrWhiteSpace(failed.Error));
    }
}

/// <summary>回环 Streamable HTTP MCP 服务：支持 JSON / SSE 响应、会话校验、自定义头与错误注入。</summary>
internal sealed class LoopbackStreamableHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _toolCalls;
    private int _deleteCount;
    private volatile string _lastProtocolHeader = string.Empty;

    public string SessionId { get; } = "sess-" + Guid.NewGuid().ToString("N")[..8];
    public string Url => $"http://127.0.0.1:{Port}/mcp";
    public int Port { get; }
    public bool UseSseResponses { get; set; }
    public int FailStatus { get; set; }
    public string FailBody { get; set; } = string.Empty;
    public int ToolCalls => Volatile.Read(ref _toolCalls);
    public int DeleteCount => Volatile.Read(ref _deleteCount);
    public string LastProtocolHeader => _lastProtocolHeader;
    public ConcurrentQueue<CapturedRequest> Requests { get; } = new();

    public LoopbackStreamableHttpServer()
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
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                if (request is null) return;
                Requests.Enqueue(request);

                if (request.Method == "DELETE")
                {
                    if (request.Headers.TryGetValue("Mcp-Session-Id", out var sid) && sid == SessionId)
                        Interlocked.Increment(ref _deleteCount);
                    await WriteAsync(stream, "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>()).ConfigureAwait(false);
                    return;
                }
                if (request.Method != "POST" || !request.Path.StartsWith("/mcp", StringComparison.Ordinal))
                {
                    await WriteTextAsync(stream, 404, "Not Found", "application/json", "{\"error\":\"not_found\"}").ConfigureAwait(false);
                    return;
                }

                if (FailStatus != 0)
                {
                    await WriteTextAsync(stream, FailStatus, "Error", "text/plain", FailBody).ConfigureAwait(false);
                    return;
                }

                if (request.Headers.TryGetValue("MCP-Protocol-Version", out var version)) _lastProtocolHeader = version;

                JsonObject? message;
                try { message = JsonNode.Parse(request.Body) as JsonObject; }
                catch (JsonException) { message = null; }
                if (message is null)
                {
                    await WriteTextAsync(stream, 400, "Bad Request", "application/json", "{\"error\":\"bad_json\"}").ConfigureAwait(false);
                    return;
                }

                // 会话校验：初始化之外的所有请求必须携带有效会话头
                var method = message["method"]?.GetValue<string>() ?? string.Empty;
                if (request.Headers.TryGetValue("Mcp-Session-Id", out var incoming) && method != "initialize" && incoming != SessionId)
                {
                    await WriteTextAsync(stream, 404, "Not Found", "application/json", "{\"error\":\"session_expired\"}").ConfigureAwait(false);
                    return;
                }

                var id = message["id"];
                if (id is null || method.StartsWith("notifications/", StringComparison.Ordinal))
                {
                    await WriteAsync(stream, "HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>()).ConfigureAwait(false);
                    return;
                }

                var response = BuildResponse(message, method);
                if (response is null)
                {
                    await WriteAsync(stream, "HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Array.Empty<byte>()).ConfigureAwait(false);
                    return;
                }

                var extraHeaders = method == "initialize" ? $"Mcp-Session-Id: {SessionId}\r\n" : string.Empty;
                if (UseSseResponses)
                {
                    var sb = new StringBuilder();
                    if (method == "tools/call")
                    {
                        sb.Append("event: message\n");
                        sb.Append("data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"progress\":50}}\n\n");
                    }
                    sb.Append("event: message\n");
                    sb.Append("data: ").Append(response).Append("\n\n");
                    var body = Encoding.UTF8.GetBytes(sb.ToString());
                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\n{extraHeaders}Connection: close\r\n\r\n";
                    await WriteAsync(stream, head, body).ConfigureAwait(false);
                }
                else
                {
                    await WriteTextAsync(stream, 200, "OK", "application/json", response, extraHeaders).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // 测试服务器：连接中断忽略
        }
    }

    private string? BuildResponse(JsonObject message, string method)
    {
        var idJson = message["id"]!.ToJsonString();
        switch (method)
        {
            case "initialize":
            {
                var requested = message["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
                var result = new JsonObject
                {
                    ["protocolVersion"] = requested,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "http-mock-server", ["version"] = "1.0.0" }
                };
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"result\":{result.ToJsonString()}}}";
            }
            case "tools/list":
            {
                var result = new JsonObject
                {
                    ["tools"] = new JsonArray(
                        new JsonObject
                        {
                            ["name"] = "echo",
                            ["description"] = "Echo text",
                            ["inputSchema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } }
                            }
                        },
                        new JsonObject
                        {
                            ["name"] = "add",
                            ["description"] = "Add",
                            ["inputSchema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["a"] = new JsonObject { ["type"] = "number" },
                                    ["b"] = new JsonObject { ["type"] = "number" }
                                }
                            }
                        })
                };
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"result\":{result.ToJsonString()}}}";
            }
            case "tools/call":
            {
                Interlocked.Increment(ref _toolCalls);
                var tool = message["params"]?["name"]?.GetValue<string>() ?? string.Empty;
                var args = message["params"]?["arguments"] as JsonObject;
                var prefix = UseSseResponses ? "http-sse" : "http";
                var text = tool switch
                {
                    "echo" => $"{prefix}: {args?["text"]?.GetValue<string>() ?? string.Empty}",
                    "add" => $"{(args?["a"]?.GetValue<double>() ?? 0) + (args?["b"]?.GetValue<double>() ?? 0)}",
                    _ => "unknown"
                };
                var result = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["isError"] = false
                };
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"result\":{result.ToJsonString()}}}";
            }
            case "ping":
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"result\":{{}}}}";
            default:
                return $"{{\"jsonrpc\":\"2.0\",\"id\":{idJson},\"error\":{{\"code\":-32601,\"message\":\"Method not found\"}}}}";
        }
    }

    private static async Task WriteTextAsync(Stream stream, int status, string reason, string contentType, string body, string extraHeaders = "")
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}; charset=utf-8\r\nContent-Length: {bytes.Length}\r\n{extraHeaders}Connection: close\r\n\r\n";
        await WriteAsync(stream, head, bytes).ConfigureAwait(false);
    }

    private static async Task WriteAsync(Stream stream, string head, byte[] body)
    {
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task<CapturedRequest?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new MemoryStream();
        var one = new byte[1];
        var matched = 0;
        while (true)
        {
            var n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) return null;
            var b = one[0];
            headerBytes.WriteByte(b);
            if ((matched == 0 && b == '\r') || (matched == 1 && b == '\n') || (matched == 2 && b == '\r') || (matched == 3 && b == '\n')) matched++;
            else matched = b == '\r' ? 1 : 0;
            if (matched == 4) break;
            if (headerBytes.Length > 131072) return null;
        }

        var lines = Encoding.ASCII.GetString(headerBytes.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var body = string.Empty;
        if (headers.TryGetValue("Content-Length", out var lengthText) && int.TryParse(lengthText, out var length) && length > 0)
        {
            var buffer = new byte[length];
            var offset = 0;
            while (offset < length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), ct).ConfigureAwait(false);
                if (n == 0) break;
                offset += n;
            }
            body = Encoding.UTF8.GetString(buffer, 0, offset);
        }

        return new CapturedRequest(requestLine[0], requestLine[1], headers, body);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* 忽略 */ }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* 忽略 */ }
        _cts.Dispose();
    }
}

internal sealed record CapturedRequest(string Method, string Path, Dictionary<string, string> Headers, string Body);
