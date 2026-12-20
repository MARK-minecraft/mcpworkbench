using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using McpWorkbench.Core;

namespace McpWorkbench.Tests;

public sealed class AgentTests
{
    [Fact]
    public void Tracker_normalizes_states_counts_tools_and_orders_sessions()
    {
        var tracker = new AgentSessionTracker();
        var t0 = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        var session = tracker.Apply(new AgentEvent { Ts = t0, Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "queued" });
        Assert.NotNull(session);
        Assert.Equal(AgentTaskState.Queued, session!.State);

        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(1), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "prompt", Project = @"C:\work\demo" })!;
        Assert.Equal(AgentTaskState.Running, session.State);
        Assert.Equal("demo", session.Title);
        Assert.Equal("C:\\work\\demo", session.Project);

        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(2), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "tool_start", Tool = "Bash", Message = "" })!;
        Assert.Equal(1, session.ToolCalls);
        Assert.Equal("Bash", session.LastTool);
        Assert.Contains("Bash", session.CurrentAction);

        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(3), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "approval_request", Tool = "Bash", Message = "rm -rf temp" })!;
        Assert.Equal(AgentTaskState.WaitingForApproval, session.State);
        Assert.Contains("rm -rf temp", session.CurrentAction);

        // progress 不得覆盖等待确认
        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(4), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "progress", Message = "thinking" })!;
        Assert.Equal(AgentTaskState.WaitingForApproval, session.State);

        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(5), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "tool_denied", Tool = "Write", Message = "deny_list" })!;
        Assert.Equal(AgentTaskState.Running, session.State);
        Assert.Equal(1, session.DeniedCalls);
        Assert.Equal("Write", session.LastTool);
        Assert.Contains("Write", session.CurrentAction);

        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(6), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "tool_end", Tool = "Bash", Success = false })!;
        Assert.Contains("工具失败", session.CurrentAction);

        session = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(7), Source = "hook", Agent = AgentKind.ClaudeCode, SessionId = "s1", Type = "complete" })!;
        Assert.Equal(AgentTaskState.Completed, session.State);
        Assert.NotNull(session.FinishedAt);
        Assert.Equal(TimeSpan.FromSeconds(7), session.Elapsed(t0.AddHours(1)));

        // 工具计数：再开一个失败会话与等待确认会话，校验排序（等待确认 > 运行中 > 排队 > 失败 > 已完成）
        tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(8), Source = "log", Agent = AgentKind.Codex, SessionId = "c1", Type = "fail", Message = "boom" });
        tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(9), Source = "log", Agent = AgentKind.Cursor, SessionId = "u1", Type = "tool_start", Tool = "edit" });
        tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(10), Source = "hook", Agent = AgentKind.GeminiCli, SessionId = "g1", Type = "approval_request", Message = "allow?" });
        tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(11), Source = "process", Agent = AgentKind.Windsurf, SessionId = "proc-4242", Type = "heartbeat", Title = "Windsurf (PID 4242)" });

        var snapshot = tracker.GetSnapshot();
        Assert.Equal(new[] { "g1", "proc-4242", "u1", "c1", "s1" }, snapshot.Select(s => s.SessionId).ToArray());
        var fallback = snapshot.First(s => s.SessionId == "proc-4242");
        Assert.True(fallback.IsFallback);
        Assert.Equal(AgentTaskState.Running, fallback.State);
        Assert.Contains("进程存活", fallback.CurrentAction);

        // 进程兜底事件不得覆盖真实 bridge/hook/log 会话
        tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(12), Source = "bridge", Agent = AgentKind.McpBridge, SessionId = "bridge-9", Type = "tool_start", Tool = "search" });
        tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(13), Source = "process", Agent = AgentKind.McpBridge, SessionId = "bridge-9", Type = "heartbeat", Title = "fallback" });
        var bridge = tracker.GetSnapshot().First(s => s.SessionId == "bridge-9");
        Assert.Equal("bridge", bridge.Source);
        Assert.False(bridge.IsFallback);
        Assert.Equal("search", bridge.LastTool);

        // 停用/退出收敛为已完成
        var stopped = tracker.Apply(new AgentEvent { Ts = t0.AddSeconds(14), Source = "process", Agent = AgentKind.Windsurf, SessionId = "proc-4242", Type = "stop" })!;
        Assert.Equal(AgentTaskState.Completed, stopped.State);

        tracker.Clear();
        Assert.Empty(tracker.GetSnapshot());
    }

    [Fact]
    public void Hook_mapper_handles_claude_codex_cursor_and_custom_events()
    {
        // Claude Code PermissionRequest
        var permission = AgentEventMapper.FromHookJson(
            "{\"session_id\":\"s1\",\"transcript_path\":\"C:\\\\tmp\\\\t.jsonl\",\"cwd\":\"C:\\\\work\\\\demo\",\"hook_event_name\":\"PermissionRequest\",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"rm -rf tmp\"}}",
            AgentKind.ClaudeCode);
        Assert.NotNull(permission);
        Assert.Equal(AgentKind.ClaudeCode, permission!.Agent);
        Assert.Equal("approval_request", permission.Type);
        Assert.Equal("s1", permission.SessionId);
        Assert.Equal("demo", permission.Title);
        Assert.Equal("C:\\work\\demo", permission.Project);
        Assert.Equal("Bash", permission.Tool);
        Assert.Equal("hook", permission.Source);

        // PreToolUse 无 tool_name 时回退到 tool_input.command
        var pre = AgentEventMapper.FromHookJson(
            "{\"hook_event_name\":\"PreToolUse\",\"session_id\":\"s2\",\"tool_input\":{\"command\":\"npm test\"}}",
            AgentKind.ClaudeCode);
        Assert.NotNull(pre);
        Assert.Equal("tool_start", pre!.Type);
        Assert.Equal("npm test", pre.Tool);

        var post = AgentEventMapper.FromHookJson(
            "{\"hook_event_name\":\"PostToolUse\",\"session_id\":\"s2\",\"tool_name\":\"Bash\",\"is_error\":true}",
            AgentKind.ClaudeCode);
        Assert.Equal("tool_end", post!.Type);
        Assert.False(post.Success);

        // Notification 文案判定为等待确认
        var notification = AgentEventMapper.FromHookJson(
            "{\"hook_event_name\":\"Notification\",\"session_id\":\"s3\",\"message\":\"Claude needs your permission to use Bash\"}",
            AgentKind.ClaudeCode);
        Assert.Equal("approval_request", notification!.Type);

        var stop = AgentEventMapper.FromHookJson("{\"hook_event_name\":\"Stop\",\"session_id\":\"s2\"}", AgentKind.ClaudeCode);
        Assert.Equal("complete", stop!.Type);

        // Codex notify（agent-turn-complete）
        var codex = AgentEventMapper.FromHookJson(
            "{\"type\":\"agent-turn-complete\",\"thread-id\":\"th-1\",\"turn-id\":\"t1\",\"cwd\":\"C:\\\\repo\",\"last-assistant-message\":\"All done\"}",
            AgentKind.Codex);
        Assert.NotNull(codex);
        Assert.Equal(AgentKind.Codex, codex!.Agent);
        Assert.Equal("complete", codex.Type);
        Assert.Equal("th-1", codex.SessionId);
        Assert.Equal("All done", codex.Message);
        Assert.Equal("repo", codex.Title);

        // Cursor hooks（beforeShellExecution / afterFileEdit）
        var cursor = AgentEventMapper.FromHookJson(
            "{\"hook_event_name\":\"beforeShellExecution\",\"agent\":\"cursor\",\"session_id\":\"cu-1\",\"command\":\"git status\"}",
            AgentKind.Cursor);
        Assert.NotNull(cursor);
        Assert.Equal(AgentKind.Cursor, cursor!.Agent);
        Assert.Equal("tool_start", cursor.Type);
        Assert.Equal("git status", cursor.Tool);

        var cursorEdit = AgentEventMapper.FromHookJson(
            "{\"hook_event_name\":\"afterFileEdit\",\"session_id\":\"cu-1\",\"file_path\":\"src/app.ts\"}",
            AgentKind.Cursor);
        Assert.Equal("tool_end", cursorEdit!.Type);
        Assert.Equal("src/app.ts", cursorEdit.Tool);

        // 自定义 webhook（agent 字段在 JSON 内）
        var custom = AgentEventMapper.FromHookJson(
            "{\"agent\":\"gemini-cli\",\"event\":\"approval_request\",\"session_id\":\"g1\",\"message\":\"Allow run?\"}");
        Assert.NotNull(custom);
        Assert.Equal(AgentKind.GeminiCli, custom!.Agent);
        Assert.Equal("approval_request", custom.Type);
        Assert.Equal("g1", custom.SessionId);

        // 容错：非法 JSON、未知事件、非对象
        Assert.Null(AgentEventMapper.FromHookJson("not json"));
        Assert.Null(AgentEventMapper.FromHookJson("{\"hook_event_name\":\"SomethingUnknown\",\"session_id\":\"x\"}"));
        Assert.Null(AgentEventMapper.FromHookJson("[1,2,3]"));
        Assert.Null(AgentEventMapper.FromHookJson(""));
        Assert.Equal("pretooluse", AgentEventMapper.NormalizeEventName("PreToolUse"));
        Assert.Equal(AgentKind.Generic, AgentKinds.Parse("unknown-agent"));
    }

    [Fact]
    public void Log_parser_handles_claude_codex_and_garbage_lines()
    {
        // Codex 会话日志
        var meta = AgentLogParser.ParseLine(
            "{\"timestamp\":\"2026-01-01T10:00:00Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\"codex-1\",\"cwd\":\"C:\\\\repo\"}}",
            AgentKind.Codex);
        Assert.NotNull(meta);
        Assert.Equal("start", meta!.Type);
        Assert.Equal("codex-1", meta.SessionId);
        Assert.Equal("C:\\repo", meta.Project);

        var started = AgentLogParser.ParseLine(
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\"t1\"}}",
            AgentKind.Codex);
        Assert.Equal("prompt", started!.Type);

        var execStart = AgentLogParser.ParseLine(
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"exec_command_begin\",\"command\":\"dir\",\"call_id\":\"1\"}}",
            AgentKind.Codex);
        Assert.Equal("tool_start", execStart!.Type);
        Assert.Equal("dir", execStart.Tool);

        var execEnd = AgentLogParser.ParseLine(
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"exec_command_end\",\"command\":\"dir\",\"exit_code\":0}}",
            AgentKind.Codex);
        Assert.Equal("tool_end", execEnd!.Type);
        Assert.True(execEnd.Success);

        var approval = AgentLogParser.ParseLine(
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"exec_approval_request\",\"command\":\"rm -rf build\"}}",
            AgentKind.Codex);
        Assert.Equal("approval_request", approval!.Type);

        var failed = AgentLogParser.ParseLine(
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"error\",\"message\":\"stream broken\"}}",
            AgentKind.Codex);
        Assert.Equal("fail", failed!.Type);

        var turnDone = AgentLogParser.ParseLine(
            "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}",
            AgentKind.Codex);
        Assert.Equal("complete", turnDone!.Type);

        Assert.Null(AgentLogParser.ParseLine("{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"}}", AgentKind.Codex));
        Assert.Null(AgentLogParser.ParseLine("{\"type\":\"response_item\",\"payload\":{\"type\":\"message\"}}", AgentKind.Codex));

        var fnCall = AgentLogParser.ParseLine(
            "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"name\":\"shell\"}}",
            AgentKind.Codex);
        Assert.Equal("tool_start", fnCall!.Type);
        Assert.Equal("shell", fnCall.Tool);

        // Claude Code transcript
        var claudeTool = AgentLogParser.ParseLine(
            "{\"type\":\"assistant\",\"sessionId\":\"s1\",\"cwd\":\"C:\\\\proj\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Read\",\"input\":{}}]}}",
            AgentKind.ClaudeCode);
        Assert.NotNull(claudeTool);
        Assert.Equal("tool_start", claudeTool!.Type);
        Assert.Equal("Read", claudeTool.Tool);
        Assert.Equal("s1", claudeTool.SessionId);
        Assert.Equal(AgentKind.ClaudeCode, claudeTool.Agent);

        var claudeResult = AgentLogParser.ParseLine(
            "{\"type\":\"user\",\"sessionId\":\"s1\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"is_error\":true,\"content\":\"failed\"}]}}",
            AgentKind.ClaudeCode);
        Assert.Equal("tool_end", claudeResult!.Type);
        Assert.False(claudeResult.Success);

        var claudeDone = AgentLogParser.ParseLine(
            "{\"type\":\"result\",\"sessionId\":\"s1\",\"subtype\":\"success\",\"result\":\"ok\"}",
            AgentKind.ClaudeCode);
        Assert.Equal("complete", claudeDone!.Type);

        var claudeFail = AgentLogParser.ParseLine(
            "{\"type\":\"result\",\"sessionId\":\"s1\",\"is_error\":true,\"result\":\"max turns\"}",
            AgentKind.ClaudeCode);
        Assert.Equal("fail", claudeFail!.Type);
        Assert.Contains("max turns", claudeFail.Message);

        var summary = AgentLogParser.ParseLine("{\"type\":\"summary\",\"sessionId\":\"s1\",\"summary\":\"Refactor auth\"}", AgentKind.ClaudeCode);
        Assert.Equal("progress", summary!.Type);

        // 容错
        Assert.Null(AgentLogParser.ParseLine("not json at all", AgentKind.Codex));
        Assert.Null(AgentLogParser.ParseLine("{\"foo\":\"bar\"}", AgentKind.Codex));
        Assert.Null(AgentLogParser.ParseLine("[]", AgentKind.Codex));
        Assert.Null(AgentLogParser.ParseLine("", AgentKind.Codex));
        Assert.Null(AgentLogParser.ParseLine("{ truncated", AgentKind.ClaudeCode));
    }

    [Fact]
    public async Task Hook_server_routes_health_events_and_errors()
    {
        var received = new List<AgentEvent>();
        var gate = new object();
        await using var server = new AgentHookServer(0, ev => { lock (gate) received.Add(ev); });
        await server.StartAsync();
        Assert.True(server.IsRunning);
        Assert.InRange(server.Port, 1, 65535);

        var health = await SendRawAsync(server.Port, "GET", "/health", null);
        Assert.Contains("200 OK", health);
        Assert.Contains("\"ok\":true", health);

        var hook = await SendRawAsync(server.Port, "POST", "/hook/claude-code",
            "{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"s-hook-1\",\"cwd\":\"C:\\\\work\\\\demo\",\"tool_name\":\"Bash\"}");
        Assert.Contains("202 Accepted", hook);
        Assert.Contains("\"accepted\":true", hook);
        Assert.Contains("\"sessionId\":\"s-hook-1\"", hook);
        lock (gate)
        {
            var ev = Assert.Single(received);
            Assert.Equal(AgentKind.ClaudeCode, ev.Agent);
            Assert.Equal("approval_request", ev.Type);
            Assert.Equal("hook", ev.Source);
            Assert.Equal("demo", ev.Title);
        }

        var query = await SendRawAsync(server.Port, "POST", "/events?agent=codex",
            "{\"type\":\"agent-turn-complete\",\"thread-id\":\"th-9\"}");
        Assert.Contains("202 Accepted", query);
        Assert.Contains("\"accepted\":true", query);
        lock (gate)
        {
            Assert.Equal(2, received.Count);
            Assert.Equal(AgentKind.Codex, received[1].Agent);
            Assert.Equal("complete", received[1].Type);
            Assert.Equal("th-9", received[1].SessionId);
        }

        // 无法识别的事件：202 + accepted false，不产生新事件
        var unknown = await SendRawAsync(server.Port, "POST", "/hook/cursor", "{\"hello\":\"world\"}");
        Assert.Contains("202 Accepted", unknown);
        Assert.Contains("\"accepted\":false", unknown);
        lock (gate) Assert.Equal(2, received.Count);

        // 非法 JSON
        var bad = await SendRawAsync(server.Port, "POST", "/hook/claude-code", "{not json");
        Assert.Contains("202 Accepted", bad);
        Assert.Contains("\"accepted\":false", bad);

        // 未知路由
        var notFound = await SendRawAsync(server.Port, "GET", "/nope", null);
        Assert.Contains("404 Not Found", notFound);

        // 缺少 Content-Length
        var empty = await SendRawAsync(server.Port, "POST", "/events", null);
        Assert.Contains("400 Bad Request", empty);

        // 超过 256KB 上限
        var tooLarge = await SendRawAsync(server.Port, "POST", "/events", null, contentLengthOverride: 300_000);
        Assert.Contains("413 Payload Too Large", tooLarge);
    }

    [Fact]
    public async Task Monitor_collects_hooks_logs_bridge_events_and_notifies()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        using var temp = new TempDirectory("mcpwb-agentlogs");
        var logDir = Path.Combine(temp.Path, "claude");
        Directory.CreateDirectory(logDir);
        var source = new AgentLogSource(AgentKind.ClaudeCode, logDir, "*.jsonl", Recursive: false);

        await using var monitor = new AgentMonitorService(ws.Paths, new[] { source }, hookPort: 0, watchProcesses: false, pollMilliseconds: 40);
        var notifications = new List<AgentSession>();
        var gate = new object();
        monitor.NeedsAttention += s => { lock (gate) notifications.Add(s); };

        await monitor.StartAsync();
        Assert.True(monitor.IsRunning);

        var status = monitor.GetStatus();
        Assert.True(status.HookListening);
        Assert.InRange(status.HookPort, 1, 65535);
        Assert.Equal(1, status.WatchedSources);
        Assert.Equal(1, status.ConfiguredSources);
        Assert.Null(status.HookError);

        // 1) hooks 端口事件 → 等待确认 + 提醒
        var resp = await SendRawAsync(status.HookPort, "POST", "/hook/claude-code",
            "{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"sess-hook\",\"cwd\":\"C:\\\\work\\\\demo\",\"tool_name\":\"Bash\",\"message\":\"Allow Bash?\"}");
        Assert.Contains("202 Accepted", resp);
        var hookSession = await WaitForAsync(() => monitor.GetSessions().FirstOrDefault(s => s.SessionId == "sess-hook"));
        Assert.NotNull(hookSession);
        Assert.Equal(AgentTaskState.WaitingForApproval, hookSession!.State);
        Assert.Equal("hook", hookSession.Source);
        Assert.Equal(AgentKind.ClaudeCode, hookSession.Agent);
        Assert.Equal("demo", hookSession.Title);
        await WaitForAsync(() =>
        {
            lock (gate) return notifications.Any(n => n.SessionId == "sess-hook" && n.State == AgentTaskState.WaitingForApproval) ? new object() : null;
        });

        // 2) 日志 tailer：新写入的 Claude Code 转录行
        var logFile = Path.Combine(logDir, "transcript.jsonl");
        await File.AppendAllTextAsync(logFile,
            "{\"type\":\"assistant\",\"sessionId\":\"sess-log\",\"cwd\":\"C:\\\\work\\\\proj\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"name\":\"Read\"}]}}\n");
        var logSession = await WaitForAsync(() => monitor.GetSessions().FirstOrDefault(s => s.SessionId == "sess-log"));
        Assert.NotNull(logSession);
        Assert.Equal("log", logSession!.Source);
        Assert.Equal(AgentTaskState.Running, logSession.State);
        Assert.Equal(1, logSession.ToolCalls);
        Assert.Equal("Read", logSession.LastTool);
        Assert.Equal("proj", logSession.Title);

        // 追加失败结果 → 仍在运行，工具失败
        await File.AppendAllTextAsync(logFile,
            "{\"type\":\"result\",\"sessionId\":\"sess-log\",\"is_error\":true,\"result\":\"boom\"}\n");
        var failedLog = await WaitForAsync(() =>
        {
            var s = monitor.GetSessions().FirstOrDefault(x => x.SessionId == "sess-log");
            return s?.State == AgentTaskState.Failed ? s : null;
        });
        Assert.NotNull(failedLog);
        await WaitForAsync(() =>
        {
            lock (gate) return notifications.Any(n => n.SessionId == "sess-log" && n.State == AgentTaskState.Failed) ? new object() : null;
        });

        // 3) 托管桥事件落盘（JSONL，含枚举字符串）
        AgentEventSpool.AppendBridge(ws.Paths, new AgentEvent
        {
            Ts = DateTimeOffset.Now, Agent = AgentKind.McpBridge, SessionId = "bridge-77", Type = "start",
            Title = "filesystem", Server = "filesystem", Project = @"C:\work\demo"
        });
        AgentEventSpool.AppendBridge(ws.Paths, new AgentEvent
        {
            Ts = DateTimeOffset.Now, Agent = AgentKind.McpBridge, SessionId = "bridge-77", Type = "tool_start",
            Title = "filesystem", Server = "filesystem", Tool = "read_file"
        });
        var bridge = await WaitForAsync(() =>
        {
            var s = monitor.GetSessions().FirstOrDefault(x => x.SessionId == "bridge-77");
            return s?.ToolCalls == 1 ? s : null;
        });
        Assert.NotNull(bridge);
        Assert.Equal("bridge", bridge!.Source);
        Assert.Equal(AgentKind.McpBridge, bridge.Agent);
        Assert.Equal("filesystem", bridge.Server);
        Assert.Equal("read_file", bridge.LastTool);
        Assert.Contains("read_file", bridge.CurrentAction);

        // activity 落盘存在且可按字符串枚举反序列化
        var activity = await File.ReadAllTextAsync(ws.Paths.AgentActivityFile);
        Assert.Contains("\"agent\":\"McpBridge\"", activity);
        Assert.Contains("\"type\":\"tool_start\"", activity);

        // 4) 清空看板与本地活动文件
        monitor.Clear();
        Assert.Empty(monitor.GetSessions());
        Assert.False(File.Exists(ws.Paths.AgentActivityFile));

        // 清空后新事件仍可正常采集
        AgentEventSpool.AppendBridge(ws.Paths, new AgentEvent
        {
            Ts = DateTimeOffset.Now, Agent = AgentKind.McpBridge, SessionId = "bridge-78", Type = "complete",
            Title = "after-clear", Server = "srv"
        });
        var afterClear = await WaitForAsync(() => monitor.GetSessions().FirstOrDefault(s => s.SessionId == "bridge-78"));
        Assert.NotNull(afterClear);
        Assert.Equal(AgentTaskState.Completed, afterClear!.State);
    }

    private static async Task<T?> WaitForAsync<T>(Func<T?> probe, int timeoutMs = 12000) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var value = probe();
            if (value is not null) return value;
            await Task.Delay(40);
        }
        return null;
    }

    private static async Task<string> SendRawAsync(int port, string method, string target, string? body, int? contentLengthOverride = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        var bodyBytes = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var contentLength = contentLengthOverride ?? (body is null ? -1 : bodyBytes.Length);
        var head = new StringBuilder();
        head.Append(method).Append(' ').Append(target).Append(" HTTP/1.1\r\n");
        head.Append("Host: 127.0.0.1:").Append(port).Append("\r\n");
        head.Append("Content-Type: application/json\r\n");
        if (contentLength >= 0) head.Append("Content-Length: ").Append(contentLength).Append("\r\n");
        head.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes);
        await stream.FlushAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
