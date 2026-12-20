using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpWorkbench.Core;
using McpWorkbench.Data;
using McpWorkbench.Runtime;

namespace McpWorkbench.Bridge;

/// <summary>
/// 托管模式代理桥：mcpwb-bridge --server &lt;id&gt; [--data-dir &lt;dir&gt;]
/// 从主库读取真实服务配置，用 JobObject 启动并托管真实 stdio 服务，在宿主与子进程之间双向透明转发；
/// 负责 initialize 握手与 tools/call 审计、工具级 allow/deny 策略、stderr 独立落盘。
/// stdout 只允许出现 MCP 协议帧，日志全部写文件。
/// </summary>
internal static class Program
{
    private static WorkbenchLog _log = null!;
    private static SqliteAuditRepository _audit = null!;
    private static string _serverId = string.Empty;
    private static List<string> _secrets = new();
    private static ServerDefinition? _server;
    private static WorkspacePaths? _paths;
    private static string _bridgeSessionId = string.Empty;

    private static async Task<int> Main(string[] args)
    {
        var serverId = Option(args, "--server");
        var dataDir = Option(args, "--data-dir");
        var paths = WorkspacePaths.Resolve(dataDir);
        paths.EnsureCreated();
        _paths = paths;
        _bridgeSessionId = "bridge-" + Environment.ProcessId;
        var bridgeLogDir = paths.BridgeLogDir;
        Directory.CreateDirectory(bridgeLogDir);
        _serverId = string.IsNullOrWhiteSpace(serverId) ? "unknown" : serverId!;
        _log = new WorkbenchLog(paths, Path.Combine("bridge", $"{_serverId}.log"));

        if (string.IsNullOrWhiteSpace(serverId))
        {
            _log.Error("缺少 --server 参数");
            return 2;
        }

        try
        {
            var db = new WorkbenchDatabase(paths);
            await db.InitializeAsync().ConfigureAwait(false);
            var repo = new WorkbenchRepository(db, new DpapiSecretProtector());
            _audit = new SqliteAuditRepository(db);
            _server = await repo.GetServerAsync(serverId!).ConfigureAwait(false);
            if (_server is null)
            {
                _log.Error($"服务不存在：{serverId}");
                return 2;
            }
            if (!_server.Enabled)
            {
                _log.Warn($"服务已停用，拒绝启动：{_server.Name}");
                await WriteAuditAsync(AuditEvents.BridgeError, "warn", new { serverId, reason = "server_disabled" }).ConfigureAwait(false);
                return 3;
            }
            if (_server.Transport != TransportKind.Stdio || string.IsNullOrWhiteSpace(_server.Command))
            {
                _log.Error("托管模式仅支持 stdio 服务");
                await WriteAuditAsync(AuditEvents.BridgeError, "warn", new { serverId, reason = "unsupported_transport" }).ConfigureAwait(false);
                return 3;
            }
        }
        catch (Exception ex)
        {
            _log.Error("桥接初始化失败", ex);
            return 2;
        }

        _secrets = Redaction.SecretsOf(_server).ToList();
        var stderrPath = Path.Combine(paths.BridgeLogDir, $"{_server.Id}.stderr.log");
        using var stderrLog = new StderrLog(stderrPath, _secrets);
        using var child = StartChild(_server, stderrLog, out var startError);
        if (child is null)
        {
            _log.Error("启动真实服务失败：" + (startError ?? "unknown"));
            await WriteAuditAsync(AuditEvents.BridgeError, "error", new { serverId = _server.Id, reason = "spawn_failed", error = Truncate(startError, 300) }).ConfigureAwait(false);
            return 4;
        }

        _log.Info($"桥接已启动：pid={Environment.ProcessId}，子进程 pid={child.ProcessId}，server=“{_server.Name}”");
        await WriteAuditAsync(AuditEvents.BridgeStart, "info", new
        {
            serverId = _server.Id,
            bridgePid = Environment.ProcessId,
            childPid = child.ProcessId,
            serverName = _server.Name
        }).ConfigureAwait(false);
        SpoolBridge("start");

        var hostOutGate = new SemaphoreSlim(1, 1);
        var pendingCalls = new ConcurrentDictionary<string, PendingToolCall>(StringComparer.Ordinal);
        var state = new BridgeState();
        using var stopCts = new CancellationTokenSource();

        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 8192, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        var hostToChild = Task.Run(() => PumpHostToChildAsync(stdin, child, hostOutGate, stdout, pendingCalls, state, stopCts.Token));
        var childToHost = Task.Run(() => PumpChildToHostAsync(child, hostOutGate, stdout, pendingCalls, state, stopCts.Token));

        await Task.WhenAny(hostToChild, childToHost).ConfigureAwait(false);
        stopCts.Cancel();
        // 任一方向结束即拆除：Dispose 会终止整个 Job（子进程树）
        try { child.Dispose(); } catch { /* 忽略 */ }
        await Task.WhenAny(Task.WhenAll(hostToChild, childToHost), Task.Delay(1500)).ConfigureAwait(false);
        _log.Info("桥接退出");
        await WriteAuditAsync(AuditEvents.BridgeExit, "info", new
        {
            serverId = _server.Id,
            bridgePid = Environment.ProcessId,
            calls = state.ToolCallCount,
            denied = state.DeniedCount
        }).ConfigureAwait(false);
        SpoolBridge("complete", message: "桥接已退出");
        return 0;
    }

    private static ManagedProcess? StartChild(ServerDefinition server, StderrLog stderrLog, out string? error)
    {
        try
        {
            var options = new ProcessLaunchOptions
            {
                Command = server.Command,
                Args = server.Args.ToList(),
                WorkingDirectory = server.Cwd,
                Env = server.Env.Select(e => e.Clone()).ToList(),
                StderrHandler = stderrLog.WriteLine
            };
            error = null;
            return ManagedProcess.Start(options);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static async Task PumpHostToChildAsync(
        StreamReader hostIn,
        ManagedProcess child,
        SemaphoreSlim hostOutGate,
        StreamWriter hostOut,
        ConcurrentDictionary<string, PendingToolCall> pendingCalls,
        BridgeState state,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await hostIn.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;

                JsonObject? obj = null;
                try { obj = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { /* 原样转发 */ }
                string? method = null;
                try { method = obj?["method"]?.GetValue<string>(); } catch (InvalidOperationException) { /* 忽略 */ }
                var idNode = obj?["id"];

                if (method == "initialize" && idNode is not null)
                {
                    state.InitializeId = idNode.DeepClone();
                    state.InitializeRequestedAt = DateTimeOffset.Now;
                }
                else if (method == "tools/call")
                {
                    var toolName = obj?["params"]?["name"]?.GetValue<string>() ?? string.Empty;
                    var decision = EvaluatePolicy(_server!, toolName);
                    if (!decision.Allowed)
                    {
                        Interlocked.Increment(ref state.DeniedCount);
                        await WriteAuditAsync(AuditEvents.BridgeToolDenied, "warn", new
                        {
                            serverId = _server!.Id,
                            tool = toolName,
                            reason = decision.Reason
                        }).ConfigureAwait(false);
                        if (idNode is not null)
                        {
                            var denial = new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["id"] = idNode.DeepClone(),
                                ["error"] = new JsonObject
                                {
                                    ["code"] = -32003,
                                    ["message"] = $"Tool '{toolName}' is denied by McpWorkbench policy"
                                }
                            };
                            await WriteHostLineAsync(hostOutGate, hostOut, denial.ToJsonString(), ct).ConfigureAwait(false);
                        }
                        _log.Warn($"工具调用被策略拒绝：{toolName}（{decision.Reason}）");
                        SpoolBridge("tool_denied", toolName, false, decision.Reason);
                        continue;
                    }

                    var key = IdKey(idNode);
                    pendingCalls[key] = new PendingToolCall(toolName, DateTimeOffset.Now);
                    Interlocked.Increment(ref state.ToolCallCount);
                    await WriteAuditAsync(AuditEvents.BridgeToolCall, "info", new
                    {
                        serverId = _server!.Id,
                        tool = toolName
                    }).ConfigureAwait(false);
                    _log.Info($"转发工具调用：{toolName}");
                    SpoolBridge("tool_start", toolName);
                }

                try
                {
                    await child.WriteLineAsync(line, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    _log.Warn("写入真实服务 stdin 失败：" + ex.Message, _secrets.ToArray());
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            _log.Error("宿主→桥接转发异常", ex, _secrets.ToArray());
        }
    }

    private static async Task PumpChildToHostAsync(
        ManagedProcess child,
        SemaphoreSlim hostOutGate,
        StreamWriter hostOut,
        ConcurrentDictionary<string, PendingToolCall> pendingCalls,
        BridgeState state,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await child.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }
                if (line is null) break;

                await WriteHostLineAsync(hostOutGate, hostOut, line, ct).ConfigureAwait(false);

                try
                {
                    await InspectChildLineAsync(line, pendingCalls, state).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Warn("审计子进程响应失败：" + ex.Message, _secrets.ToArray());
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            _log.Error("子进程→宿主转发异常", ex, _secrets.ToArray());
        }
    }

    private static async Task InspectChildLineAsync(string line, ConcurrentDictionary<string, PendingToolCall> pendingCalls, BridgeState state)
    {
        JsonObject? obj;
        try { obj = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { return; }
        if (obj is null) return;
        if (obj.ContainsKey("method")) return; // 服务端发起的请求/通知
        var idNode = obj["id"];
        if (idNode is null) return;

        var initId = state.InitializeId;
        if (initId is not null && JsonNode.DeepEquals(initId, idNode))
        {
            state.InitializeId = null;
            var ok = obj.ContainsKey("result") && !obj.ContainsKey("error");
            string? protocol = null;
            string? errorMessage = null;
            if (ok) protocol = obj["result"]?["protocolVersion"]?.GetValue<string>();
            else
            {
                var err = obj["error"] as JsonObject;
                errorMessage = err?["message"]?.GetValue<string>();
            }
            await WriteAuditAsync(AuditEvents.BridgeHandshake, ok ? "info" : "warn", new
            {
                serverId = _server!.Id,
                ok,
                protocolVersion = protocol,
                error = Truncate(Redaction.Scrub(errorMessage, _secrets), 200),
                durationMs = (long)(DateTimeOffset.Now - state.InitializeRequestedAt).TotalMilliseconds
            }).ConfigureAwait(false);
            _log.Info(ok ? $"握手完成，协议版本 {protocol}" : $"握手失败：{errorMessage}");
            SpoolBridge("progress", message: ok ? $"握手完成，协议版本 {protocol}" : "握手失败");
            return;
        }

        var key = IdKey(idNode);
        if (pendingCalls.TryRemove(key, out var call))
        {
            var isError = false;
            string? errorMessage = null;
            if (obj.TryGetPropertyValue("error", out var errorNode) && errorNode is not null)
            {
                isError = true;
                errorMessage = (errorNode as JsonObject)?["message"]?.GetValue<string>();
            }
            else if (obj["result"]?["isError"] is JsonValue isErrVal && isErrVal.TryGetValue<bool>(out var flag) && flag)
            {
                isError = true;
            }
            await WriteAuditAsync(AuditEvents.BridgeToolResult, isError ? "warn" : "info", new
            {
                serverId = _server!.Id,
                tool = call.Tool,
                ok = !isError,
                error = Truncate(Redaction.Scrub(errorMessage, _secrets), 200),
                durationMs = (long)(DateTimeOffset.Now - call.StartedAt).TotalMilliseconds
            }).ConfigureAwait(false);
            SpoolBridge("tool_end", call.Tool, !isError, Truncate(Redaction.Scrub(errorMessage, _secrets), 160));
        }
    }

    /// <summary>把桥接转发过程中的阶段/工具事件上报到本地 Agent 看板（失败静默，不影响协议转发）。</summary>
    private static void SpoolBridge(string type, string tool = "", bool? success = null, string message = "")
    {
        if (_paths is null || _server is null) return;
        AgentEventSpool.AppendBridge(_paths, new AgentEvent
        {
            Ts = DateTimeOffset.Now,
            Agent = AgentKind.McpBridge,
            SessionId = _bridgeSessionId,
            Type = type,
            Title = _server.Name,
            Server = _server.Name,
            Project = _server.Cwd ?? string.Empty,
            Tool = tool ?? string.Empty,
            Success = success,
            Message = message ?? string.Empty
        });
    }

    private static PolicyDecision EvaluatePolicy(ServerDefinition server, string tool)
    {
        if (server.ToolDenyList.Any(t => string.Equals(t, tool, StringComparison.Ordinal)))
            return new PolicyDecision(false, "deny_list");
        if (server.ToolAllowList.Count > 0 && !server.ToolAllowList.Any(t => string.Equals(t, tool, StringComparison.Ordinal)))
            return new PolicyDecision(false, "not_in_allow_list");
        return new PolicyDecision(true, string.Empty);
    }

    private static async Task WriteHostLineAsync(SemaphoreSlim gate, StreamWriter writer, string line, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ct.IsCancellationRequested) await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string IdKey(JsonNode? id) => id?.ToJsonString() ?? string.Empty;

    private static async Task WriteAuditAsync(string eventName, string level, object detail)
    {
        try
        {
            await _audit.WriteAsync(new AuditEntry
            {
                Ts = DateTimeOffset.Now,
                ServerId = _serverId == "unknown" ? null : _serverId,
                Event = eventName,
                Level = level,
                DetailJson = JsonSerializer.Serialize(detail, JsonDefaults.Compact),
                Source = "bridge"
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"写审计失败：{eventName}：{ex.Message}");
        }
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max];
    }

    private static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name) return args[i + 1];
        }
        return null;
    }

    private sealed class BridgeState
    {
        public JsonNode? InitializeId;
        public DateTimeOffset InitializeRequestedAt;
        public int ToolCallCount;
        public int DeniedCount;
    }

    private sealed record PendingToolCall(string Tool, DateTimeOffset StartedAt);

    private sealed record PolicyDecision(bool Allowed, string Reason);

    /// <summary>把真实服务的 stderr 逐行（脱敏后）追加到独立文件，与协议流完全分离。</summary>
    private sealed class StderrLog : IDisposable
    {
        private readonly object _gate = new();
        private readonly StreamWriter _writer;
        private readonly List<string> _secrets;

        public StderrLog(string path, List<string> secrets)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _secrets = secrets;
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.None);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: false) { AutoFlush = true, NewLine = "\n" };
        }

        public void WriteLine(string line)
        {
            var scrubbed = Redaction.Scrub(line, _secrets);
            lock (_gate)
            {
                try { _writer.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss.fff}] {scrubbed}"); } catch { /* 忽略 */ }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                try { _writer.Dispose(); } catch { /* 忽略 */ }
            }
        }
    }
}
