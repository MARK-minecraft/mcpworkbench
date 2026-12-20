using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpWorkbench.Core;

namespace McpWorkbench.Runtime;

public enum ProtocolDirection
{
    ClientToServer,
    ServerToClient,
    Info
}

public sealed class ProtocolFrame
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public ProtocolDirection Direction { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Note { get; init; } = string.Empty;
}

public class McpException : Exception
{
    public McpException(string message) : base(message) { }
    public McpException(string message, Exception inner) : base(message, inner) { }
}

public sealed class McpTimeoutException : McpException
{
    public string Method { get; }
    public TimeSpan Timeout { get; }
    public McpTimeoutException(string method, TimeSpan timeout)
        : base($"{method} 请求超时（{timeout.TotalSeconds:0.###} 秒）")
    {
        Method = method;
        Timeout = timeout;
    }
}

public sealed class McpRpcException : McpException
{
    public string Method { get; }
    public int Code { get; }
    public string DataJson { get; }
    public McpRpcException(string method, int code, string message, string dataJson = "") : base($"{method} 返回错误 {code}：{message}")
    {
        Method = method;
        Code = code;
        DataJson = dataJson;
    }
}

public sealed class McpConnectionClosedException : McpException
{
    public McpConnectionClosedException(string message) : base(message) { }
}

public sealed class McpTransportException : McpException
{
    public McpTransportException(string message) : base(message) { }
    public McpTransportException(string message, Exception inner) : base(message, inner) { }
}

public sealed class McpHandshakeException : McpException
{
    public McpHandshakeException(string message) : base(message) { }
    public McpHandshakeException(string message, Exception inner) : base(message, inner) { }
}

public interface IMcpTransport : IAsyncDisposable
{
    event Action<ProtocolFrame>? Frame;
    Task StartAsync(CancellationToken ct = default);
    Task SendAsync(string json, CancellationToken ct = default);
    IAsyncEnumerable<string> ReadMessagesAsync(CancellationToken ct = default);
}

/// <summary>Streamable HTTP 传输（MCP 2025-03-26 起）：单端点 POST JSON-RPC，响应为 JSON 或 SSE 流，支持 Mcp-Session-Id 会话与协议版本头。</summary>
public interface IStreamableHttpMcpTransport : IMcpTransport
{
}

public sealed class StdioMcpTransport : IMcpTransport
{
    private readonly ServerDefinition _server;
    private ManagedProcess? _process;
    private int _disposed;

    public event Action<ProtocolFrame>? Frame;
    public event Action<string>? StderrLine;

    public StdioMcpTransport(ServerDefinition server)
    {
        _server = server.Clone();
    }

    public int? ProcessId => _process?.ProcessId;

    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_process is not null) return Task.CompletedTask;
        var options = new ProcessLaunchOptions
        {
            Command = _server.Command,
            Args = new List<string>(_server.Args),
            WorkingDirectory = _server.Cwd,
            Env = _server.Env.Select(e => e.Clone()).ToList(),
            StderrHandler = line => StderrLine?.Invoke(line)
        };
        // 同步启动：失败（找不到命令 / 工作目录不存在 / CreateProcess 失败）直接抛出 ProcessStartException
        _process = ManagedProcess.Start(options);
        return Task.CompletedTask;
    }

    public async Task SendAsync(string json, CancellationToken ct = default)
    {
        var process = _process ?? throw new McpTransportException("stdio 传输尚未启动");
        Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.ClientToServer, Text = json });
        try
        {
            await process.WriteLineAsync(json, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new McpTransportException("写入服务端 stdin 失败：" + ex.Message, ex);
        }
    }

    public async IAsyncEnumerable<string> ReadMessagesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var process = _process ?? throw new McpTransportException("stdio 传输尚未启动");
        while (true)
        {
            string? line;
            try
            {
                line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                yield break;
            }
            if (line is null) yield break;
            if (line.Length == 0) continue;
            Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.ServerToClient, Text = line });
            yield return line;
        }
    }

    public IReadOnlyList<string> GetStderrSnapshot() => _process?.GetStderrSnapshot() ?? Array.Empty<string>();

    public string GetStderrTail(int maxChars = 600) => _process?.GetStderrTail(maxChars) ?? string.Empty;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var process = _process;
        _process = null;
        if (process is not null)
        {
            await Task.Run(process.Dispose).ConfigureAwait(false);
        }
    }
}

/// <summary>SSE 传输（MCP 2024-11-05 远程传输）：GET 事件流取得 endpoint，POST JSON-RPC，经 message 事件接收响应。</summary>
public sealed class SseMcpTransport : IMcpTransport
{
    private readonly ServerDefinition _server;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<string> _messages = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource<Uri> _endpointTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _readTask;
    private HttpResponseMessage? _streamResponse;
    private Stream? _stream;
    private Uri? _endpoint;
    private int _disposed;

    public event Action<ProtocolFrame>? Frame;

    public SseMcpTransport(ServerDefinition server)
    {
        _server = server.Clone();
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (!Uri.TryCreate(_server.Url, UriKind.Absolute, out var baseUri))
            throw new McpTransportException($"SSE URL 无效：{_server.Url}");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        using var request = new HttpRequestMessage(HttpMethod.Get, baseUri);
        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        ApplyHeaders(request);
        try
        {
            _streamResponse = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException("SSE 连接超时或被取消");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpTransportException($"SSE 连接失败：{ex.Message}", ex);
        }
        if (!_streamResponse.IsSuccessStatusCode)
        {
            var code = (int)_streamResponse.StatusCode;
            _streamResponse.Dispose();
            _streamResponse = null;
            throw new McpTransportException($"SSE 连接失败：HTTP {code}");
        }
        _stream = await _streamResponse.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
        _readTask = Task.Run(() => ReadSseLoopAsync(_stream, _cts.Token));
        try
        {
            _endpoint = await _endpointTcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException("等待 SSE endpoint 事件超时");
        }
        Frame?.Invoke(new ProtocolFrame
        {
            Direction = ProtocolDirection.Info,
            Text = _endpoint.ToString(),
            Note = "SSE endpoint"
        });
    }

    private async Task ReadSseLoopAsync(Stream stream, CancellationToken ct)
    {
        var eventName = "message";
        var data = new StringBuilder();
        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    if (data.Length > 0) Dispatch(eventName, data.ToString());
                    break;
                }
                if (line.Length == 0)
                {
                    if (data.Length > 0) Dispatch(eventName, data.ToString());
                    eventName = "message";
                    data.Clear();
                    continue;
                }
                if (line[0] == ':') continue;
                var colon = line.IndexOf(':');
                string field, value;
                if (colon < 0)
                {
                    field = line;
                    value = string.Empty;
                }
                else
                {
                    field = line[..colon];
                    value = line[(colon + 1)..];
                    if (value.StartsWith(' ')) value = value[1..];
                }
                if (field == "event") eventName = value;
                else if (field == "data")
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                }
            }
            _endpointTcs.TrySetException(new McpTransportException("SSE 流已关闭，未收到 endpoint 事件"));
            _messages.Writer.TryComplete();
        }
        catch (OperationCanceledException)
        {
            _endpointTcs.TrySetCanceled();
            _messages.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            _endpointTcs.TrySetException(new McpTransportException("SSE 读取失败：" + ex.Message, ex));
            _messages.Writer.TryComplete();
        }
    }

    private void Dispatch(string eventName, string data)
    {
        if (eventName == "endpoint")
        {
            var text = data.Trim();
            Uri? resolved = null;
            if (!string.IsNullOrEmpty(text) && Uri.TryCreate(new Uri(_server.Url), text, out var uri)) resolved = uri;
            if (resolved is not null)
            {
                _endpoint = resolved;
                _endpointTcs.TrySetResult(resolved);
            }
            else
            {
                _endpointTcs.TrySetException(new McpTransportException($"无效的 SSE endpoint：{text}"));
            }
            return;
        }
        if (eventName == "message" && data.Length > 0)
        {
            Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.ServerToClient, Text = data });
            _messages.Writer.TryWrite(data);
        }
    }

    public async Task SendAsync(string json, CancellationToken ct = default)
    {
        var endpoint = _endpoint ?? throw new McpTransportException("SSE 传输尚未就绪");
        Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.ClientToServer, Text = json });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, new UTF8Encoding(false), "application/json")
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        ApplyHeaders(request);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new McpTransportException($"SSE POST 失败：HTTP {(int)response.StatusCode}");
            await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpTransportException("SSE POST 失败：" + ex.Message, ex);
        }
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        foreach (var header in _server.Headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key)) continue;
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
    }

    public async IAsyncEnumerable<string> ReadMessagesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var message in _messages.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* 忽略 */ }
        try { _stream?.Dispose(); } catch { /* 忽略 */ }
        try { _streamResponse?.Dispose(); } catch { /* 忽略 */ }
        _endpointTcs.TrySetCanceled();
        _messages.Writer.TryComplete();
        _http.Dispose();
        var task = _readTask;
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* 忽略 */ }
        }
        _cts.Dispose();
    }
}

/// <summary>
/// Streamable HTTP 传输（MCP 2025-03-26 / 2025-06-18）：向单一 MCP 端点 POST JSON-RPC 消息，
/// Accept 同时声明 application/json 与 text/event-stream；响应按 Content-Type 分别为 JSON 或 SSE 事件流。
/// 记住 initialize 响应头里的 Mcp-Session-Id 并在后续请求中回传，协商完成后附带 MCP-Protocol-Version；
/// 关闭时尽力发送 DELETE 终止会话。不主动打开 GET 服务端推送流（可选能力）。
/// </summary>
public sealed class StreamableHttpMcpTransport : IStreamableHttpMcpTransport
{
    private readonly ServerDefinition _server;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<string> _messages = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private volatile string? _sessionId;
    private volatile string? _negotiatedVersion;
    private int _started;
    private int _disposed;

    public event Action<ProtocolFrame>? Frame;

    public StreamableHttpMcpTransport(ServerDefinition server)
    {
        _server = server.Clone();
        var handler = new SocketsHttpHandler
        {
            // 不自动跟随重定向：307/308 会重放 POST 并可能丢失会话头，直接报错更可诊断
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string? SessionId => _sessionId;

    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(_server.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new McpTransportException($"Streamable HTTP URL 无效：{_server.Url}");
        }
        Interlocked.Exchange(ref _started, 1);
        Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.Info, Text = _server.Url, Note = "Streamable HTTP" });
        return Task.CompletedTask;
    }

    public async Task SendAsync(string json, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _started) == 0) throw new McpTransportException("Streamable HTTP 传输尚未启动");
        var uri = new Uri(_server.Url);
        Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.ClientToServer, Text = json });
        var requestId = TryGetRequestId(json);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(json, new UTF8Encoding(false), "application/json")
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        ApplyHeaders(request);
        var session = _sessionId;
        if (!string.IsNullOrEmpty(session)) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        var version = _negotiatedVersion;
        if (!string.IsNullOrEmpty(version)) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException("Streamable HTTP 请求被取消或会话已关闭");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new McpTransportException($"Streamable HTTP 连接失败：{ex.Message}", ex);
        }

        using (response)
        {
            // 会话头在响应头阶段就返回（initialize 的响应体可能还是长流），需在读取正文前记录
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
            {
                var sid = sessionValues.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(sid)) _sessionId = sid!.Trim();
            }

            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var detail = await ReadErrorDetailAsync(response, linked.Token).ConfigureAwait(false);
                var message = status == 404
                    ? $"Streamable HTTP 会话已失效（HTTP 404），请重新连接{detail}"
                    : $"Streamable HTTP 请求失败：HTTP {status}{detail}";
                throw new McpTransportException(message);
            }
            if (status == 202) return; // 通知 / 客户端响应：已接受，无正文

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await ReadEventStreamAsync(response, requestId, linked.Token).ConfigureAwait(false);
            }
            else
            {
                var body = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(body)) DispatchMessage(body.Trim());
            }
        }
    }

    private async Task ReadEventStreamAsync(HttpResponseMessage response, long? requestId, CancellationToken ct)
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
        var eventName = "message";
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                break;
            }

            if (line is null)
            {
                if (data.Length > 0 && DispatchEvent(eventName, data.ToString(), requestId)) break;
                break;
            }
            if (line.Length == 0)
            {
                var payload = data.ToString();
                data.Clear();
                var currentName = eventName;
                eventName = "message";
                if (payload.Length > 0 && DispatchEvent(currentName, payload, requestId)) break;
                continue;
            }
            if (line[0] == ':') continue;
            var colon = line.IndexOf(':');
            string field, value;
            if (colon < 0)
            {
                field = line;
                value = string.Empty;
            }
            else
            {
                field = line[..colon];
                value = line[(colon + 1)..];
                if (value.StartsWith(' ')) value = value[1..];
            }
            if (field == "event") eventName = value;
            else if (field == "data")
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(value);
            }
        }
    }

    /// <summary>处理一个 SSE 事件；若它是当前请求的 JSON-RPC 响应则返回 true，便于及时停止读取长连接。</summary>
    private bool DispatchEvent(string eventName, string payload, long? requestId)
    {
        if (eventName.Length != 0 && !eventName.Equals("message", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(payload)) return false;
        var text = payload.Trim();
        DispatchMessage(text);
        return requestId is not null && IsResponseFor(text, requestId.Value);
    }

    private void DispatchMessage(string text)
    {
        CaptureNegotiatedVersion(text);
        Frame?.Invoke(new ProtocolFrame { Direction = ProtocolDirection.ServerToClient, Text = text });
        _messages.Writer.TryWrite(text);
    }

    private void CaptureNegotiatedVersion(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
            {
                var version = pv.GetString();
                if (!string.IsNullOrWhiteSpace(version)) _negotiatedVersion = version;
            }
        }
        catch (JsonException)
        {
            // 非 JSON 内容交由上游忽略
        }
    }

    private static long? TryGetRequestId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var id)) return null;
            if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var numeric)) return numeric;
            if (id.ValueKind == JsonValueKind.String && long.TryParse(id.GetString(), out var parsed)) return parsed;
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static bool IsResponseFor(string text, long requestId)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("id", out var id)) return false;
            long idValue;
            if (id.ValueKind == JsonValueKind.Number)
            {
                if (!id.TryGetInt64(out idValue)) return false;
            }
            else if (id.ValueKind == JsonValueKind.String)
            {
                if (!long.TryParse(id.GetString(), out idValue)) return false;
            }
            else
            {
                return false;
            }
            return idValue == requestId &&
                   (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<string> ReadErrorDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            text = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
            if (text.Length > 300) text = text[..300] + "…";
            return "：" + Redaction.Scrub(text, Redaction.SecretsOf(_server));
        }
        catch
        {
            return string.Empty;
        }
    }

    private void ApplyHeaders(HttpRequestMessage request)
    {
        foreach (var header in _server.Headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key)) continue;
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
    }

    public async IAsyncEnumerable<string> ReadMessagesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var message in _messages.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var session = _sessionId;
        try { _cts.Cancel(); } catch { /* 忽略 */ }
        _messages.Writer.TryComplete();
        if (!string.IsNullOrEmpty(session) && Volatile.Read(ref _started) != 0)
        {
            // 按协议尽力通知服务端终止会话；失败不影响清理
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(_server.Url));
                ApplyHeaders(request);
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
                var version = _negotiatedVersion;
                if (!string.IsNullOrEmpty(version)) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // 忽略终止会话失败
            }
        }
        _http.Dispose();
        _cts.Dispose();
    }
}

public sealed class McpToolInfo
{
    public string Name { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InputSchemaJson { get; set; } = "{}";
    public string RawJson { get; set; } = "{}";

    public static McpToolInfo FromJson(JsonElement element)
    {
        var name = element.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
        var title = element.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty;
        var desc = element.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : string.Empty;
        var schema = element.TryGetProperty("inputSchema", out var s) ? Pretty(s) : "{}";
        return new McpToolInfo
        {
            Name = name,
            Title = title,
            Description = desc,
            InputSchemaJson = schema,
            RawJson = Pretty(element)
        };
    }

    private static string Pretty(JsonElement el)
    {
        try
        {
            using var doc = JsonDocument.Parse(el.GetRawText());
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException)
        {
            return el.GetRawText();
        }
    }

    /// <summary>根据 inputSchema 生成参数编辑器的初始 JSON 模板。</summary>
    public string BuildArgumentsTemplate()
    {
        try
        {
            var node = JsonNode.Parse(InputSchemaJson) as JsonObject;
            var props = node?["properties"] as JsonObject;
            var result = new JsonObject();
            if (props is not null)
            {
                foreach (var (name, schemaNode) in props)
                {
                    var type = (schemaNode as JsonObject)?["type"]?.GetValue<string>() ?? "string";
                    result[name] = type switch
                    {
                        "number" or "integer" => JsonValue.Create(0),
                        "boolean" => JsonValue.Create(false),
                        "array" => new JsonArray(),
                        "object" => new JsonObject(),
                        "null" => null,
                        _ => JsonValue.Create(string.Empty)
                    };
                }
            }
            return result.ToJsonString(JsonDefaults.Indented);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "{}";
        }
    }
}

public sealed class McpInitializeResult
{
    public string ProtocolVersion { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string ServerVersion { get; set; } = string.Empty;
    public string RawResultJson { get; set; } = "{}";
}

/// <summary>MCP JSON-RPC 2.0 协议客户端；传输层抽象为 IMcpTransport（stdio / SSE）。</summary>
public sealed class McpClient : IAsyncDisposable
{
    public const string ClientProtocolVersion = "2025-06-18";
    private readonly IMcpTransport _transport;
    private readonly StdioMcpTransport? _stdio;
    private readonly ConcurrentDictionary<long, PendingCall> _pending = new();
    private readonly CancellationTokenSource _readerCts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private Task? _readerTask;
    private long _nextId;
    private int _started;
    private int _disposed;
    private volatile Exception? _closedFailure;

    public event Action<ProtocolFrame>? Frame;
    public event Action<string>? StderrLine;
    public event Action<string>? Notification;

    public McpClient(IMcpTransport transport)
    {
        _transport = transport;
        _transport.Frame += frame => Frame?.Invoke(frame);
        if (transport is StdioMcpTransport stdio)
        {
            _stdio = stdio;
            stdio.StderrLine += line => StderrLine?.Invoke(line);
        }
    }

    public static McpClient Create(ServerDefinition server)
    {
        IMcpTransport transport = server.Transport switch
        {
            TransportKind.Sse => new SseMcpTransport(server),
            TransportKind.StreamableHttp => new StreamableHttpMcpTransport(server),
            _ => new StdioMcpTransport(server)
        };
        return new McpClient(transport);
    }

    public int? ProcessId => _stdio?.ProcessId;

    public IReadOnlyList<string> GetStderrSnapshot() => _stdio?.GetStderrSnapshot() ?? Array.Empty<string>();

    public string GetStderrTail(int maxChars = 600) => _stdio?.GetStderrTail(maxChars) ?? string.Empty;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            await _transport.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _started, 0);
            throw;
        }
        _readerTask = Task.Run(() => ReadLoopAsync(_readerCts.Token));
    }

    public async Task<McpInitializeResult> InitializeAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var parameters = new JsonObject
        {
            ["protocolVersion"] = ClientProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "McpWorkbench",
                ["version"] = "1.0.0"
            }
        };

        JsonElement result;
        try
        {
            result = await SendRequestCoreAsync("initialize", parameters, timeout, ct, notifyCancel: false).ConfigureAwait(false);
        }
        catch (McpTimeoutException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpException ex)
        {
            throw new McpHandshakeException("initialize 失败：" + ex.Message, ex);
        }

        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("protocolVersion", out var pv) ||
            pv.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(pv.GetString()))
        {
            throw new McpHandshakeException("initialize 响应缺少 protocolVersion");
        }

        var info = new McpInitializeResult
        {
            ProtocolVersion = pv.GetString()!,
            RawResultJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
        };
        if (result.TryGetProperty("serverInfo", out var serverInfo) && serverInfo.ValueKind == JsonValueKind.Object)
        {
            if (serverInfo.TryGetProperty("name", out var sn) && sn.ValueKind == JsonValueKind.String) info.ServerName = sn.GetString() ?? string.Empty;
            if (serverInfo.TryGetProperty("version", out var sv) && sv.ValueKind == JsonValueKind.String) info.ServerVersion = sv.GetString() ?? string.Empty;
        }

        try
        {
            await SendNotificationAsync("notifications/initialized", null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpException ex)
        {
            throw new McpHandshakeException("发送 notifications/initialized 失败：" + ex.Message, ex);
        }
        return info;
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 200; page++)
        {
            var parameters = new JsonObject();
            if (cursor is not null) parameters["cursor"] = cursor;
            var result = await SendRequestCoreAsync("tools/list", parameters, timeout, ct, notifyCancel: false).ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("tools", out var toolsNode) || toolsNode.ValueKind != JsonValueKind.Array)
                throw new McpHandshakeException("tools/list 响应缺少 tools 数组");
            foreach (var tool in toolsNode.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object) continue;
                var info = McpToolInfo.FromJson(tool);
                if (!string.IsNullOrWhiteSpace(info.Name)) tools.Add(info);
            }

            string? next = null;
            if (result.TryGetProperty("nextCursor", out var nextNode) && nextNode.ValueKind == JsonValueKind.String)
            {
                var candidate = nextNode.GetString();
                if (!string.IsNullOrWhiteSpace(candidate)) next = candidate;
            }
            if (next is null) break;
            if (!seenCursors.Add(next)) throw new McpHandshakeException("tools/list 分页游标重复，已中止");
            cursor = next;
        }
        return tools;
    }

    public Task<JsonElement> CallToolAsync(string toolName, JsonNode? arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        var parameters = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = arguments is null ? new JsonObject() : arguments.DeepClone()
        };
        return SendRequestCoreAsync("tools/call", parameters, timeout, ct, notifyCancel: true);
    }

    public Task<JsonElement> SendRequestAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken ct = default) =>
        SendRequestCoreAsync(method, parameters, timeout, ct, notifyCancel: false);

    private async Task<JsonElement> SendRequestCoreAsync(string method, JsonNode? parameters, TimeSpan timeout, CancellationToken ct, bool notifyCancel)
    {
        if (Volatile.Read(ref _started) == 0) throw new InvalidOperationException("客户端尚未启动");
        if (_closedFailure is not null) throw _closedFailure;

        var id = Interlocked.Increment(ref _nextId);
        var pending = new PendingCall(method);
        _pending[id] = pending;
        var message = BuildRequest(id, method, parameters);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout != Timeout.InfiniteTimeSpan) timeoutCts.CancelAfter(timeout);
        try
        {
            await SendRawAsync(message, timeoutCts.Token).ConfigureAwait(false);
            return await pending.Tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (notifyCancel) _ = NotifyCancelledSafeAsync(id, "timeout");
            throw new McpTimeoutException(method, timeout);
        }
        catch (OperationCanceledException)
        {
            if (notifyCancel) _ = NotifyCancelledSafeAsync(id, "cancelled");
            throw;
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpTransportException($"{method} 请求失败：{ex.Message}", ex);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task SendNotificationAsync(string method, JsonNode? parameters, CancellationToken ct = default)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters is not null) message["params"] = parameters.DeepClone();
        await SendRawAsync(Serialize(message), ct).ConfigureAwait(false);
    }

    private async Task SendRawAsync(string json, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _transport.SendAsync(json, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task NotifyCancelledSafeAsync(long requestId, string reason)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendNotificationAsync("notifications/cancelled", new JsonObject
            {
                ["requestId"] = requestId,
                ["reason"] = reason
            }, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 取消失败不影响调用方
        }
    }

    private static string BuildRequest(long id, string method, JsonNode? parameters)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters is not null) message["params"] = parameters.DeepClone();
        return Serialize(message);
    }

    private static string Serialize(JsonObject message) => message.ToJsonString(JsonDefaults.Compact);

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        Exception failure;
        try
        {
            await foreach (var line in _transport.ReadMessagesAsync(ct).WithCancellation(ct).ConfigureAwait(false))
            {
                HandleIncomingLine(line);
            }
            failure = new McpConnectionClosedException("服务端已关闭协议流");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            failure = new McpConnectionClosedException("会话已关闭");
        }
        catch (McpException ex)
        {
            failure = ex;
        }
        catch (Exception ex)
        {
            failure = new McpTransportException("读取协议流失败：" + ex.Message, ex);
        }

        _closedFailure = failure;
        foreach (var pair in _pending)
        {
            pair.Value.Tcs.TrySetException(failure);
        }
    }

    private void HandleIncomingLine(string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("method", out var methodNode) && methodNode.ValueKind == JsonValueKind.String)
            {
                var method = methodNode.GetString() ?? string.Empty;
                try { Notification?.Invoke(method); } catch { /* 忽略订阅者异常 */ }
                if (root.TryGetProperty("id", out var requestId) && requestId.ValueKind != JsonValueKind.Null)
                {
                    var idClone = requestId.Clone();
                    _ = Task.Run(() => RespondToServerRequestAsync(idClone, method));
                }
                return;
            }

            if (!TryGetId(root, out var id)) return;
            if (!_pending.TryRemove(id, out var pending)) return;

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var codeEl) && codeEl.TryGetInt32(out var c) ? c : -32603;
                var message = error.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String ? msgEl.GetString() ?? "unknown error" : "unknown error";
                var data = error.TryGetProperty("data", out var dataEl) ? dataEl.GetRawText() : string.Empty;
                pending.Tcs.TrySetException(new McpRpcException(pending.Method, code, message, data));
                return;
            }

            if (root.TryGetProperty("result", out var result))
            {
                pending.Tcs.TrySetResult(result.Clone());
                return;
            }

            pending.Tcs.TrySetException(new McpHandshakeException("JSON-RPC 响应既无 result 也无 error"));
        }
    }

    private async Task RespondToServerRequestAsync(JsonElement idElement, string method)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(idElement.GetRawText())
        };
        if (method == "ping")
        {
            response["result"] = new JsonObject();
        }
        else if (method == "roots/list")
        {
            response["result"] = new JsonObject { ["roots"] = new JsonArray() };
        }
        else
        {
            response["error"] = new JsonObject
            {
                ["code"] = -32601,
                ["message"] = $"Method not found: {method}"
            };
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await SendRawAsync(Serialize(response), cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 回复服务端反向请求失败不致命
        }
    }

    private static bool TryGetId(JsonElement root, out long id)
    {
        id = 0;
        if (!root.TryGetProperty("id", out var idEl)) return false;
        if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out id)) return true;
        if (idEl.ValueKind == JsonValueKind.String && long.TryParse(idEl.GetString(), out id)) return true;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _readerCts.Cancel(); } catch { /* 忽略 */ }
        try { await _transport.DisposeAsync().ConfigureAwait(false); } catch { /* 忽略 */ }
        var reader = _readerTask;
        if (reader is not null)
        {
            try { await reader.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* 忽略 */ }
        }
        var failure = new McpConnectionClosedException("会话已释放");
        _closedFailure ??= failure;
        foreach (var pair in _pending)
        {
            pair.Value.Tcs.TrySetException(failure);
        }
        _pending.Clear();
        _readerCts.Dispose();
        _sendGate.Dispose();
    }

    private sealed class PendingCall
    {
        public PendingCall(string method) => Method = method;
        public string Method { get; }
        public TaskCompletionSource<JsonElement> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>把 MCP 客户端封装为批量校验探针：分类 ok / spawn_failed / handshake_failed / timeout。</summary>
public sealed class McpServerProbe : IValidationProbe
{
    public async Task<ProbeResult> ProbeAsync(ServerDefinition server, TimeSpan timeout, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        McpClient? client = null;
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(timeout);
        var secrets = Redaction.SecretsOf(server).ToList();
        try
        {
            client = McpClient.Create(server);
            await client.StartAsync(overall.Token).ConfigureAwait(false);
            await client.InitializeAsync(timeout, overall.Token).ConfigureAwait(false);
            var tools = await client.ListToolsAsync(timeout, overall.Token).ConfigureAwait(false);
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.Ok,
                LatencyMs = sw.ElapsedMilliseconds,
                ToolCount = tools.Count,
                StderrExcerpt = Redaction.Scrub(client.GetStderrTail(600), secrets)
            };
        }
        catch (ProcessStartException ex)
        {
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.SpawnFailed,
                LatencyMs = sw.ElapsedMilliseconds,
                Error = Redaction.Scrub(ex.Message, secrets)
            };
        }
        catch (McpTimeoutException ex)
        {
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.Timeout,
                LatencyMs = sw.ElapsedMilliseconds,
                StderrExcerpt = Redaction.Scrub(client?.GetStderrTail(600) ?? string.Empty, secrets),
                Error = Redaction.Scrub(ex.Message, secrets)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.Timeout,
                LatencyMs = sw.ElapsedMilliseconds,
                StderrExcerpt = Redaction.Scrub(client?.GetStderrTail(600) ?? string.Empty, secrets),
                Error = $"校验超时（{timeout.TotalSeconds:0.###} 秒）"
            };
        }
        catch (McpTransportException ex) when (ex.Message.Contains("SSE 连接", StringComparison.Ordinal))
        {
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.HandshakeFailed,
                LatencyMs = sw.ElapsedMilliseconds,
                Error = Redaction.Scrub(ex.Message, secrets)
            };
        }
        catch (McpException ex)
        {
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.HandshakeFailed,
                LatencyMs = sw.ElapsedMilliseconds,
                StderrExcerpt = Redaction.Scrub(client?.GetStderrTail(600) ?? string.Empty, secrets),
                Error = Redaction.Scrub(ex.Message, secrets)
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ProbeResult
            {
                Status = ValidationStatus.HandshakeFailed,
                LatencyMs = sw.ElapsedMilliseconds,
                StderrExcerpt = Redaction.Scrub(client?.GetStderrTail(600) ?? string.Empty, secrets),
                Error = Redaction.Scrub($"{ex.GetType().Name}: {ex.Message}", secrets)
            };
        }
        finally
        {
            if (client is not null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* 忽略 */ }
            }
        }
    }
}
