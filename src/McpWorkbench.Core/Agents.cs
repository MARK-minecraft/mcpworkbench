using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpWorkbench.Core;

/// <summary>统一任务状态：不同 Agent 的“进度”只能归一为阶段 + 最近动作 + 用时。</summary>
public enum AgentTaskState
{
    Queued,
    Running,
    WaitingForApproval,
    Completed,
    Failed
}

public enum AgentKind
{
    McpBridge,
    ClaudeCode,
    Codex,
    Cursor,
    GeminiCli,
    Windsurf,
    Cline,
    OpenCode,
    Aider,
    Generic
}

public static class AgentKinds
{
    public static string DisplayName(this AgentKind kind) => kind switch
    {
        AgentKind.McpBridge => "McpWorkbench 托管桥",
        AgentKind.ClaudeCode => "Claude Code",
        AgentKind.Codex => "Codex CLI",
        AgentKind.Cursor => "Cursor",
        AgentKind.GeminiCli => "Gemini CLI",
        AgentKind.Windsurf => "Windsurf",
        AgentKind.Cline => "Cline",
        AgentKind.OpenCode => "OpenCode",
        AgentKind.Aider => "Aider",
        _ => "通用 Agent"
    };

    public static string Slug(this AgentKind kind) => kind switch
    {
        AgentKind.McpBridge => "bridge",
        AgentKind.ClaudeCode => "claude-code",
        AgentKind.Codex => "codex",
        AgentKind.Cursor => "cursor",
        AgentKind.GeminiCli => "gemini-cli",
        AgentKind.Windsurf => "windsurf",
        AgentKind.Cline => "cline",
        AgentKind.OpenCode => "opencode",
        AgentKind.Aider => "aider",
        _ => "generic"
    };

    public static AgentKind Parse(string? value)
    {
        var key = (value ?? string.Empty).Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-");
        return key switch
        {
            "bridge" or "mcpwb" or "mcpworkbench" or "mcp-bridge" or "mcpworkbench-bridge" => AgentKind.McpBridge,
            "claude" or "claude-code" or "claudecode" => AgentKind.ClaudeCode,
            "codex" or "codex-cli" or "codexcli" or "openai-codex" => AgentKind.Codex,
            "cursor" or "cursor-agent" or "cursor-cli" => AgentKind.Cursor,
            "gemini" or "gemini-cli" or "geminicli" => AgentKind.GeminiCli,
            "windsurf" or "codeium" or "cascade" => AgentKind.Windsurf,
            "cline" => AgentKind.Cline,
            "opencode" or "open-code" => AgentKind.OpenCode,
            "aider" => AgentKind.Aider,
            _ => AgentKind.Generic
        };
    }

    public static string ProcessName(this AgentKind kind) => kind switch
    {
        AgentKind.ClaudeCode => "claude",
        AgentKind.Codex => "codex",
        AgentKind.Cursor => "Cursor",
        AgentKind.GeminiCli => "gemini",
        AgentKind.Windsurf => "Windsurf",
        AgentKind.OpenCode => "opencode",
        _ => string.Empty
    };
}

public static class AgentTaskStates
{
    public static string DisplayName(this AgentTaskState state) => state switch
    {
        AgentTaskState.Queued => "排队",
        AgentTaskState.Running => "运行中",
        AgentTaskState.WaitingForApproval => "等待确认",
        AgentTaskState.Completed => "已完成",
        AgentTaskState.Failed => "失败",
        _ => state.ToString()
    };

    public static string Key(this AgentTaskState state) => state switch
    {
        AgentTaskState.Queued => "queued",
        AgentTaskState.Running => "running",
        AgentTaskState.WaitingForApproval => "waiting-approval",
        AgentTaskState.Completed => "completed",
        AgentTaskState.Failed => "failed",
        _ => "running"
    };
}

/// <summary>归一化 Agent 事件。所有适配器（桥接、hooks 端口、日志 tailer、进程兜底）最终都产出它。</summary>
public sealed class AgentEvent
{
    [JsonPropertyName("ts")] public DateTimeOffset Ts { get; set; } = DateTimeOffset.Now;
    [JsonPropertyName("source")] public string Source { get; set; } = "hook";
    [JsonPropertyName("agent")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AgentKind Agent { get; set; } = AgentKind.Generic;
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = "default";
    [JsonPropertyName("type")] public string Type { get; set; } = "progress";
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("project")] public string Project { get; set; } = string.Empty;
    [JsonPropertyName("tool")] public string Tool { get; set; } = string.Empty;
    [JsonPropertyName("server")] public string Server { get; set; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("success")] public bool? Success { get; set; }
}

public sealed class AgentSession
{
    public AgentKind Agent { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Project { get; set; } = string.Empty;
    public AgentTaskState State { get; set; } = AgentTaskState.Queued;
    public string CurrentAction { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string LastTool { get; set; } = string.Empty;
    public bool IsFallback { get; set; }
    public int ToolCalls { get; set; }
    public int DeniedCalls { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public List<AgentEvent> RecentEvents { get; set; } = new();

    public TimeSpan Elapsed(DateTimeOffset? now = null)
    {
        var end = FinishedAt ?? now ?? DateTimeOffset.Now;
        var span = end - StartedAt;
        return span < TimeSpan.Zero ? TimeSpan.Zero : span;
    }

    public AgentSession Clone()
    {
        var copy = (AgentSession)MemberwiseClone();
        copy.RecentEvents = RecentEvents.ToList();
        return copy;
    }
}

/// <summary>事件 -> 会话状态机。相同 Agent + SessionId 聚合为一条任务；解析失败不修改现有状态。</summary>
public sealed class AgentSessionTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public AgentSession? Apply(AgentEvent ev)
    {
        if (ev is null) return null;
        lock (_gate)
        {
            var key = ev.Agent + ":" + ev.SessionId;
            _sessions.TryGetValue(key, out var session);
            if (session is null)
            {
                session = new AgentSession
                {
                    Agent = ev.Agent,
                    SessionId = string.IsNullOrWhiteSpace(ev.SessionId) ? "default" : ev.SessionId,
                    StartedAt = ev.Ts,
                    UpdatedAt = ev.Ts,
                    State = ev.Type == "queued" ? AgentTaskState.Queued : AgentTaskState.Running
                };
                _sessions[key] = session;
            }
            else if (ev.Source == "process" && session.Source is "bridge" or "hook" or "log")
            {
                // 真实日志/桥接事件优先于进程存活兜底，不被覆盖
                return session;
            }

            if (!string.IsNullOrWhiteSpace(ev.Title)) session.Title = Truncate(ev.Title, 100);
            if (!string.IsNullOrWhiteSpace(ev.Project)) session.Project = Truncate(ev.Project, 240);
            if (!string.IsNullOrWhiteSpace(ev.Server)) session.Server = Truncate(ev.Server, 80);
            if (session.Title.Length == 0) session.Title = DeriveTitle(ev, session);
            session.Source = ev.Source;
            session.IsFallback = ev.Source == "process";
            session.UpdatedAt = ev.Ts;
            if (ev.Ts < session.StartedAt) session.StartedAt = ev.Ts;

            switch (ev.Type)
            {
                case "queued":
                    session.State = AgentTaskState.Queued;
                    session.CurrentAction = "排队中";
                    session.FinishedAt = null;
                    break;
                case "start":
                    session.State = AgentTaskState.Running;
                    session.CurrentAction = "已启动";
                    session.FinishedAt = null;
                    break;
                case "prompt":
                    session.State = AgentTaskState.Running;
                    session.CurrentAction = "处理请求";
                    session.FinishedAt = null;
                    break;
                case "tool_start":
                    session.ToolCalls++;
                    session.LastTool = Truncate(ev.Tool, 80);
                    session.State = AgentTaskState.Running;
                    session.CurrentAction = ev.Tool.Length > 0 ? $"调用工具：{Truncate(ev.Tool, 60)}" : "调用工具";
                    session.FinishedAt = null;
                    break;
                case "tool_end":
                    session.LastTool = string.IsNullOrWhiteSpace(ev.Tool) ? session.LastTool : Truncate(ev.Tool, 80);
                    session.State = AgentTaskState.Running;
                    session.CurrentAction = ev.Success == false
                        ? $"工具失败：{session.LastTool}"
                        : (session.LastTool.Length > 0 ? $"工具完成：{session.LastTool}" : "工具调用完成");
                    session.FinishedAt = null;
                    break;
                case "tool_denied":
                    session.DeniedCalls++;
                    session.LastTool = Truncate(ev.Tool, 80);
                    session.State = AgentTaskState.Running;
                    session.CurrentAction = ev.Tool.Length > 0 ? $"工具被拒绝：{Truncate(ev.Tool, 60)}" : "工具调用被拒绝";
                    break;
                case "approval_request":
                    session.State = AgentTaskState.WaitingForApproval;
                    var detail = !string.IsNullOrWhiteSpace(ev.Message) ? Truncate(ev.Message, 80) : Truncate(ev.Tool, 60);
                    session.CurrentAction = detail.Length > 0 ? $"等待确认：{detail}" : "等待确认";
                    session.FinishedAt = null;
                    break;
                case "progress":
                case "heartbeat":
                    if (session.State != AgentTaskState.WaitingForApproval)
                    {
                        session.State = AgentTaskState.Running;
                        session.CurrentAction = !string.IsNullOrWhiteSpace(ev.Message)
                            ? Truncate(ev.Message, 80)
                            : (session.IsFallback ? "进程存活（未识别到日志事件）" : "运行中");
                    }
                    break;
                case "complete":
                case "stop":
                    session.State = AgentTaskState.Completed;
                    session.CurrentAction = ev.Source == "process" ? "进程已退出" : (ev.Message.Length > 0 ? Truncate(ev.Message, 80) : "已完成");
                    session.FinishedAt = ev.Ts;
                    break;
                case "fail":
                    session.State = AgentTaskState.Failed;
                    session.CurrentAction = ev.Message.Length > 0 ? $"失败：{Truncate(ev.Message, 80)}" : "失败";
                    session.FinishedAt = ev.Ts;
                    break;
                default:
                    session.State = AgentTaskState.Running;
                    session.CurrentAction = "运行中";
                    break;
            }

            session.RecentEvents.Add(ev);
            if (session.RecentEvents.Count > 24) session.RecentEvents.RemoveRange(0, session.RecentEvents.Count - 24);
            return session;
        }
    }

    private static string DeriveTitle(AgentEvent ev, AgentSession session)
    {
        if (!string.IsNullOrWhiteSpace(ev.Project))
        {
            var trimmed = ev.Project.TrimEnd('\\', '/');
            var leaf = trimmed.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(leaf)) return Truncate(leaf!, 100);
        }
        // 尚无项目路径时保留空标题，由看板回退显示会话标识；后续事件带来路径时再补标题
        return string.Empty;
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max]);

    public IReadOnlyList<AgentSession> GetSnapshot()
    {
        lock (_gate)
        {
            return _sessions.Values
                .OrderBy(s => StateOrder(s.State))
                .ThenByDescending(s => s.UpdatedAt)
                .Select(s => s.Clone())
                .ToList();
        }
    }

    private static int StateOrder(AgentTaskState state) => state switch
    {
        AgentTaskState.WaitingForApproval => 0,
        AgentTaskState.Running => 1,
        AgentTaskState.Queued => 2,
        AgentTaskState.Failed => 3,
        _ => 4
    };

    public void Clear()
    {
        lock (_gate) _sessions.Clear();
    }
}

internal static class AgentText
{
    public static string? Text(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                var value = property.Value;
                switch (value.ValueKind)
                {
                    case JsonValueKind.String:
                        return value.GetString();
                    case JsonValueKind.Number:
                        return value.GetRawText();
                    case JsonValueKind.Array:
                        foreach (var item in value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String) return item.GetString();
                            if (item.ValueKind == JsonValueKind.Object)
                            {
                                var nested = Text(item, "text", "content", "message");
                                if (!string.IsNullOrWhiteSpace(nested)) return nested;
                            }
                        }
                        return null;
                }
            }
        }
        return null;
    }

    public static JsonElement? Object(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object)
                    return property.Value;
            }
        }
        return null;
    }
}

/// <summary>通用 hooks JSON 适配器：兼容 Claude Code hooks、Codex notify、Cursor hooks 与任意自定义 webhook。</summary>
public static class AgentEventMapper
{
    public static AgentEvent? FromHookJson(string? json, AgentKind? agentHint = null, string? sessionIdFallback = null, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return FromHookElement(doc.RootElement, agentHint, sessionIdFallback, now);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AgentEvent? FromHookElement(JsonElement root, AgentKind? agentHint = null, string? sessionIdFallback = null, DateTimeOffset? now = null)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var agentText = AgentText.Text(root, "agent", "agent_kind", "agentKind", "client", "app");
        var agent = agentText is not null ? AgentKinds.Parse(agentText) : (agentHint ?? AgentKind.Generic);
        if (agent == AgentKind.Generic && agentHint is not null) agent = agentHint.Value;

        var hookName = AgentText.Text(root, "hook_event_name", "hookEventName", "event", "event_name", "eventType", "type", "event_type", "status");
        var payload = AgentText.Object(root, "payload", "data");
        if (string.IsNullOrWhiteSpace(hookName) && payload is not null)
            hookName = AgentText.Text(payload.Value, "type", "event", "event_name", "status", "hook_event_name");
        var normalized = NormalizeEventName(hookName);
        var message = AgentText.Text(root, "message", "text", "prompt", "last-assistant-message", "reason", "summary");
        if (string.IsNullOrWhiteSpace(message) && payload is not null)
            message = AgentText.Text(payload.Value, "message", "text", "reason", "summary");

        var type = MapEventName(normalized, message);
        if (type is null) return null;

        var sessionId = AgentText.Text(root, "session_id", "sessionId", "thread-id", "thread_id", "threadId", "conversation_id", "conversationId", "chat_id", "task_id")
                        ?? (payload is not null ? AgentText.Text(payload.Value, "session_id", "sessionId", "thread_id", "id") : null)
                        ?? sessionIdFallback;
        if (string.IsNullOrWhiteSpace(sessionId)) sessionId = "default";

        var cwd = AgentText.Text(root, "cwd", "project", "workspace", "workspacePath", "working_directory");
        var title = AgentText.Text(root, "title", "task", "task_name", "name");
        if (string.IsNullOrWhiteSpace(cwd) && payload is not null)
            cwd = AgentText.Text(payload.Value, "cwd", "project", "workspace");
        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(cwd))
        {
            var trimmed = cwd!.TrimEnd('\\', '/');
            title = trimmed.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        }

        var tool = AgentText.Text(root, "tool_name", "toolName", "tool", "function_name");
        if (string.IsNullOrWhiteSpace(tool) && payload is not null)
            tool = AgentText.Text(payload.Value, "name", "tool_name", "tool");
        if (normalized is "functioncall" or "pretooluse" or "toolcall" or "exec_command_begin" or "beforeshellexecution" or "beforemcpexecution" or "beforereadfile" or "aftershellexecution" or "aftermcpexecution" or "afterfileedit" && string.IsNullOrWhiteSpace(tool))
        {
            var input = AgentText.Object(root, "tool_input", "toolInput", "input");
            if (input is not null) tool = AgentText.Text(input.Value, "command", "file_path", "path", "pattern", "url");
        }
        if (string.IsNullOrWhiteSpace(tool))
            tool = AgentText.Text(root, "command", "file_path", "path");

        var success = (bool?)null;
        if (root.TryGetProperty("is_error", out var isError) && isError.ValueKind is JsonValueKind.True or JsonValueKind.False)
            success = !isError.GetBoolean();
        if (payload is not null && payload.Value.TryGetProperty("is_error", out var payloadIsError) && payloadIsError.ValueKind is JsonValueKind.True or JsonValueKind.False)
            success = !payloadIsError.GetBoolean();

        return new AgentEvent
        {
            Ts = ParseTimestamp(root) ?? now ?? DateTimeOffset.Now,
            Source = "hook",
            Agent = agent,
            SessionId = sessionId!,
            Type = type,
            Title = title ?? string.Empty,
            Project = cwd ?? string.Empty,
            Tool = Truncate(tool, 80),
            Message = Truncate(message, 200),
            Success = success
        };
    }

    public static string NormalizeEventName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder();
        foreach (var ch in value.Trim())
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    public static string? MapEventName(string normalized, string? message)
    {
        switch (normalized)
        {
            case "beforesubmitprompt":
                return "prompt";
            case "beforeshellexecution":
            case "beforemcpexecution":
            case "beforereadfile":
            case "beforetabfileread":
                return "tool_start";
            case "aftershellexecution":
            case "aftermcpexecution":
            case "afterfileedit":
            case "aftertabfileedit":
                return "tool_end";
            case "afteragentresponse":
            case "afteragentthought":
                return "progress";
            case "queued":
            case "queue":
            case "taskqueued":
            case "pending":
                return "queued";
            case "start":
            case "started":
            case "sessionstart":
            case "session_start":
                return "start";
            case "prompt":
            case "userprompt":
            case "userpromptsubmit":
            case "promptsubmitted":
            case "task_started":
            case "taskstarted":
            case "turn_started":
            case "turnstarted":
            case "submitted":
                return "prompt";
            case "pretooluse":
            case "toolstart":
            case "toolstarted":
            case "toolcall":
            case "tool_call":
            case "functioncall":
            case "function_call":
            case "tooluse":
            case "exec_command_begin":
            case "commandexecutionbegin":
            case "customtoolcall":
            case "patchapplybegin":
                return "tool_start";
            case "posttooluse":
            case "toolend":
            case "toolfinished":
            case "toolresult":
            case "tool_result":
            case "functioncalloutput":
            case "function_call_output":
            case "exec_command_end":
            case "commandexecutionend":
            case "customtoolcalloutput":
            case "patchapplyend":
                return "tool_end";
            case "approval":
            case "approvalrequest":
            case "approval_request":
            case "permission":
            case "permissionrequest":
            case "permission_request":
            case "waitingapproval":
            case "waitingforapproval":
            case "execapprovalrequest":
            case "confirm":
            case "confirmation":
                return "approval_request";
            case "complete":
            case "completed":
            case "done":
            case "finished":
            case "success":
            case "stop":
            case "stopped":
            case "sessionend":
            case "session_end":
            case "task_complete":
            case "taskcompleted":
            case "taskcomplete":
            case "turn_complete":
            case "turncomplete":
            case "turncompleted":
            case "agentturncomplete":
            case "subagentstop":
                return "complete";
            case "fail":
            case "failed":
            case "error":
            case "cancelled":
            case "canceled":
            case "timeout":
                return "fail";
            case "progress":
            case "running":
            case "heartbeat":
            case "agentmessage":
            case "assistantmessage":
            case "message":
            case "notification":
            case "precompact":
                if (!string.IsNullOrWhiteSpace(message) && IsApprovalText(message)) return "approval_request";
                return normalized == "progress" || normalized == "heartbeat" ? normalized : "progress";
            default:
                return null;
        }
    }

    private static bool IsApprovalText(string message) =>
        message.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("approval", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("waiting for your input", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("needs your", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("确认") || message.Contains("批准") || message.Contains("允许");

    private static DateTimeOffset? ParseTimestamp(JsonElement root)
    {
        var raw = AgentText.Text(root, "timestamp", "ts", "time", "created_at", "createdAt");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var ts) ? ts : null;
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max]);
}

/// <summary>JSONL 日志 tailer 解析器：容错读取 Claude Code 会话转录、Codex 会话事件与通用 hook 行。</summary>
public static class AgentLogParser
{
    public static AgentEvent? ParseLine(string? line, AgentKind agent, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var text = line.Trim();
        if (!text.StartsWith('{')) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var ts = ParseTimestamp(root) ?? now ?? DateTimeOffset.Now;
            var rootType = AgentText.Text(root, "type") ?? string.Empty;

            if (rootType.Equals("session_meta", StringComparison.OrdinalIgnoreCase))
            {
                var payload = AgentText.Object(root, "payload");
                if (payload is null) return null;
                return BaseEvent(payload.Value, AgentKind.Codex, ts, "start", payload.Value);
            }
            if (rootType.Equals("event_msg", StringComparison.OrdinalIgnoreCase))
            {
                var payload = AgentText.Object(root, "payload");
                if (payload is null) return null;
                var pType = AgentText.Text(payload.Value, "type") ?? string.Empty;
                var normalized = AgentEventMapper.NormalizeEventName(pType);
                string? type = normalized switch
                {
                    "taskstarted" or "turnstarted" or "user_message" or "usermessage" => "prompt",
                    "taskcomplete" or "turncomplete" or "turncompleted" => "complete",
                    "execcommandbegin" or "commandexecutionbegin" or "mcptoolcallbegin" => "tool_start",
                    "execcommandend" or "commandexecutionend" or "mcptoolcallend" => "tool_end",
                    "execapprovalrequest" or "approvalrequest" or "applypatchapprovalrequest" => "approval_request",
                    "error" or "streamerror" or "turnfailed" => "fail",
                    "agentmessage" or "agentreasoning" or "tokencount" or "contextcompacted" => "progress",
                    _ => AgentEventMapper.MapEventName(normalized, null)
                };
                if (type is null) return null;
                if (type == "progress" && pType.Contains("token", StringComparison.OrdinalIgnoreCase)) return null;
                return BaseEvent(root, AgentKind.Codex, ts, type, payload.Value);
            }
            if (rootType.Equals("response_item", StringComparison.OrdinalIgnoreCase))
            {
                var payload = AgentText.Object(root, "payload");
                if (payload is null) return null;
                var pType = AgentEventMapper.NormalizeEventName(AgentText.Text(payload.Value, "type"));
                string? type = pType switch
                {
                    "functioncall" or "customtoolcall" or "localtoolcall" => "tool_start",
                    "functioncalloutput" or "customtoolcalloutput" or "localtoolcalloutput" => "tool_end",
                    _ => null
                };
                if (type is null) return null;
                return BaseEvent(root, AgentKind.Codex, ts, type, payload.Value);
            }

            // Claude Code transcript / hook JSON lines
            var sessionId = AgentText.Text(root, "sessionId", "session_id", "conversationId", "chatId");
            if (sessionId is not null && (rootType is "user" or "assistant" or "system" or "summary" or "result" or "progress"))
            {
                var project = AgentText.Text(root, "cwd", "project", "workspace") ?? string.Empty;
                if (rootType == "result")
                {
                    var isError = root.TryGetProperty("is_error", out var errFlag) && errFlag.ValueKind == JsonValueKind.True;
                    return new AgentEvent
                    {
                        Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId,
                        Type = isError ? "fail" : "complete", Project = project,
                        Message = Truncate(AgentText.Text(root, "result", "subtype"), 160)
                    };
                }
                if (rootType == "summary")
                {
                    return new AgentEvent
                    {
                        Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId,
                        Type = "progress", Project = project, Title = AgentText.Text(root, "summary", "title") ?? string.Empty
                    };
                }
                if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
                {
                    var role = AgentText.Text(message, "role") ?? rootType;
                    if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        var toolEvents = new List<AgentEvent>();
                        foreach (var item in content.EnumerateArray())
                        {
                            var itemType = AgentText.Text(item, "type");
                            if (itemType == "tool_use")
                            {
                                toolEvents.Add(new AgentEvent
                                {
                                    Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId,
                                    Type = "tool_start", Project = project, Tool = AgentText.Text(item, "name") ?? string.Empty
                                });
                            }
                            else if (itemType == "tool_result")
                            {
                                var isError = item.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                                toolEvents.Add(new AgentEvent
                                {
                                    Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId,
                                    Type = "tool_end", Project = project, Success = !isError
                                });
                            }
                        }
                        if (toolEvents.Count > 0)
                            return toolEvents.FirstOrDefault(e => e.Type == "tool_end") ?? toolEvents[0];
                        var textPart = AgentText.Text(message, "content");
                        if (role == "user")
                            return new AgentEvent { Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId, Type = "prompt", Project = project, Message = Truncate(textPart, 120) };
                        return new AgentEvent { Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId, Type = "progress", Project = project, Message = Truncate(textPart, 120) };
                    }
                    var plain = AgentText.Text(message, "content");
                    return new AgentEvent
                    {
                        Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId,
                        Type = role == "user" ? "prompt" : "progress", Project = project, Message = Truncate(plain, 120)
                    };
                }
                return new AgentEvent
                {
                    Ts = ts, Source = "log", Agent = AgentKind.ClaudeCode, SessionId = sessionId,
                    Type = rootType == "user" ? "prompt" : "progress", Project = project
                };
            }

            // 其他 Agent：按通用 hook JSON 行解析
            return AgentEventMapper.FromHookElement(root, agent, null, ts);
        }
    }

    private static AgentEvent BaseEvent(JsonElement root, AgentKind agent, DateTimeOffset ts, string type, JsonElement payload)
    {
        var sessionId = AgentText.Text(root, "session_id", "sessionId")
                        ?? AgentText.Text(payload, "id", "session_id", "sessionId", "thread_id", "conversation_id")
                        ?? "default";
        var cwd = AgentText.Text(root, "cwd") ?? AgentText.Text(payload, "cwd", "project", "workspace") ?? string.Empty;
        var tool = AgentText.Text(payload, "name", "tool_name", "tool", "command");
        var message = AgentText.Text(payload, "message", "text", "reason", "last_agent_message", "last-assistant-message");
        bool? success = null;
        if (payload.TryGetProperty("exit_code", out var code) && code.TryGetInt32(out var exitCode)) success = exitCode == 0;
        if (payload.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
        {
            var s = status.GetString() ?? string.Empty;
            if (s.Contains("error", StringComparison.OrdinalIgnoreCase) || s.Contains("fail", StringComparison.OrdinalIgnoreCase)) success = false;
            else if (s.Contains("ok", StringComparison.OrdinalIgnoreCase) || s.Contains("success", StringComparison.OrdinalIgnoreCase)) success = true;
        }
        return new AgentEvent
        {
            Ts = ts,
            Source = "log",
            Agent = agent,
            SessionId = sessionId,
            Type = type,
            Project = cwd,
            Tool = Truncate(tool, 80),
            Message = Truncate(message, 200),
            Success = success
        };
    }

    private static DateTimeOffset? ParseTimestamp(JsonElement root)
    {
        var raw = AgentText.Text(root, "timestamp", "ts", "time", "created_at", "createdAt");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var ts) ? ts : null;
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : (text.Length <= max ? text : text[..max]);
}

public sealed record AgentLogSource(AgentKind Agent, string Directory, string Pattern = "*.jsonl", bool Recursive = true);

public static class AgentLogSources
{
    public static IReadOnlyList<AgentLogSource> Defaults()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var list = new List<AgentLogSource>
        {
            new(AgentKind.ClaudeCode, Path.Combine(home, ".claude", "projects")),
            new(AgentKind.Codex, Path.Combine(home, ".codex", "sessions")),
            new(AgentKind.Cursor, Path.Combine(appData, "Cursor", "logs"), "*.log", true),
            new(AgentKind.Cursor, Path.Combine(home, ".cursor", "agents"), "*.jsonl"),
            new(AgentKind.GeminiCli, Path.Combine(home, ".gemini", "tmp"), "*.jsonl"),
            new(AgentKind.Windsurf, Path.Combine(home, ".codeium", "windsurf"), "*.jsonl"),
            new(AgentKind.Windsurf, Path.Combine(home, ".windsurf"), "*.jsonl"),
            new(AgentKind.Cline, Path.Combine(appData, "Code", "User", "globalStorage", "saoudrizwan.claude-dev", "tasks"), "*.json"),
            new(AgentKind.OpenCode, Path.Combine(home, ".local", "share", "opencode"), "*.jsonl"),
            new(AgentKind.Aider, Path.Combine(home, ".aider"), "*.jsonl")
        };
        return list;
    }
}

/// <summary>回环 HTTP hooks 接收端口：POST /hook/{agent} 或 POST /events（JSON body 内 agent 字段），GET /health。</summary>
public sealed class AgentHookServer : IAsyncDisposable, IDisposable
{
    private readonly int _requestedPort;
    private readonly Action<AgentEvent> _sink;
    private readonly Action<string>? _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    public int Port { get; private set; }
    public bool IsRunning => _loop is { IsCompleted: false };
    public string? LastError { get; private set; }

    public AgentHookServer(int port, Action<AgentEvent> sink, Action<string>? log = null)
    {
        _requestedPort = port;
        _sink = sink;
        _log = log;
    }

    public Task StartAsync()
    {
        if (_listener is not null) return Task.CompletedTask;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, _requestedPort);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _loop = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Port = 0;
            _listener = null;
        }
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; }
            catch (Exception ex) { LastError = ex.Message; }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var token = timeout.Token;
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                var headerBytes = new List<byte>(1024);
                var buf = new byte[4096];
                int headerEnd = -1;
                while (headerEnd < 0 && headerBytes.Count < 64 * 1024)
                {
                    var read = await stream.ReadAsync(buf, token).ConfigureAwait(false);
                    if (read <= 0) break;
                    for (var i = 0; i < read; i++)
                    {
                        headerBytes.Add(buf[i]);
                        if (headerEnd < 0 && headerBytes.Count >= 4 &&
                            headerBytes[^4] == (byte)'\r' && headerBytes[^3] == (byte)'\n' &&
                            headerBytes[^2] == (byte)'\r' && headerBytes[^1] == (byte)'\n')
                            headerEnd = headerBytes.Count - 4;
                    }
                }
                if (headerEnd < 0)
                {
                    await WriteResponseAsync(stream, 400, "{\"accepted\":false,\"error\":\"bad request\"}", token).ConfigureAwait(false);
                    return;
                }
                var headerText = Encoding.ASCII.GetString(headerBytes.GetRange(0, headerEnd).ToArray());
                var extra = headerBytes.GetRange(headerEnd + 4, headerBytes.Count - headerEnd - 4).ToArray();
                var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    await WriteResponseAsync(stream, 400, "{\"accepted\":false,\"error\":\"bad request\"}", token).ConfigureAwait(false);
                    return;
                }
                var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (requestLine.Length < 2)
                {
                    await WriteResponseAsync(stream, 400, "{\"accepted\":false,\"error\":\"bad request\"}", token).ConfigureAwait(false);
                    return;
                }
                var method = requestLine[0].ToUpperInvariant();
                var target = requestLine[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
                var route = target.Split('?')[0];

                if (method == "GET" && route.TrimEnd('/') == "/health")
                {
                    await WriteResponseAsync(stream, 200, JsonSerializer.Serialize(new { ok = true, service = "McpWorkbench agent hooks", port = Port }), token).ConfigureAwait(false);
                    return;
                }
                if (method != "POST" || !(route.StartsWith("/hook", StringComparison.OrdinalIgnoreCase) || route.StartsWith("/events", StringComparison.OrdinalIgnoreCase)))
                {
                    await WriteResponseAsync(stream, 404, "{\"accepted\":false,\"error\":\"not found\"}", token).ConfigureAwait(false);
                    return;
                }

                var contentLength = headers.TryGetValue("Content-Length", out var lenText) && int.TryParse(lenText, out var parsedLen) ? parsedLen : 0;
                if (contentLength <= 0 || contentLength > 256 * 1024)
                {
                    await WriteResponseAsync(stream, contentLength > 256 * 1024 ? 413 : 400, "{\"accepted\":false,\"error\":\"invalid content-length\"}", token).ConfigureAwait(false);
                    return;
                }
                var body = new byte[contentLength];
                var copied = Math.Min(extra.Length, contentLength);
                Array.Copy(extra, body, copied);
                while (copied < contentLength)
                {
                    var read = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), token).ConfigureAwait(false);
                    if (read <= 0) break;
                    copied += read;
                }
                if (copied < contentLength)
                {
                    await WriteResponseAsync(stream, 400, "{\"accepted\":false,\"error\":\"incomplete body\"}", token).ConfigureAwait(false);
                    return;
                }
                var text = Encoding.UTF8.GetString(body, 0, copied);
                var agentHint = AgentKindHintFromRoute(route, target);
                var ev = AgentEventMapper.FromHookJson(text, agentHint, null, DateTimeOffset.Now);
                if (ev is null)
                {
                    await WriteResponseAsync(stream, 202, "{\"accepted\":false,\"reason\":\"unrecognized payload\"}", token).ConfigureAwait(false);
                    return;
                }
                ev.Source = "hook";
                _sink(ev);
                await WriteResponseAsync(stream, 202, JsonSerializer.Serialize(new { accepted = true, type = ev.Type, sessionId = ev.SessionId, agent = ev.Agent.Slug() }), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _log?.Invoke("agent hook 处理失败：" + ex.Message);
            }
        }
    }

    private static AgentKind? AgentKindHintFromRoute(string route, string target)
    {
        var segments = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && (segments[0].Equals("hook", StringComparison.OrdinalIgnoreCase) || segments[0].Equals("events", StringComparison.OrdinalIgnoreCase)))
        {
            var kind = AgentKinds.Parse(segments[1]);
            if (kind != AgentKind.Generic) return kind;
        }
        var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("agent", StringComparison.OrdinalIgnoreCase))
            {
                var kind = AgentKinds.Parse(Uri.UnescapeDataString(kv[1]));
                if (kind != AgentKind.Generic) return kind;
            }
        }
        return null;
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string json, CancellationToken ct)
    {
        var reason = status switch { 200 => "OK", 202 => "Accepted", 400 => "Bad Request", 404 => "Not Found", 413 => "Payload Too Large", _ => "Error" };
        var body = Encoding.UTF8.GetBytes(json);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _loop?.Wait(600); } catch { }
        try { _cts?.Dispose(); } catch { }
        _listener = null;
        _cts = null;
        _loop = null;
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        if (_loop is not null)
        {
            try { await Task.WhenAny(_loop, Task.Delay(1000)).ConfigureAwait(false); } catch { }
        }
        try { _cts?.Dispose(); } catch { }
        _listener = null;
        _cts = null;
        _loop = null;
    }
}

/// <summary>
/// 本地 Agent 守护进程（运行在应用进程内）：统一采集托管桥事件、日志 tailer、hooks 接收端口与进程存活兜底，
/// 经 <see cref="AgentSessionTracker"/> 归一为统一任务状态供看板与提醒使用。
/// </summary>
public sealed class AgentMonitorService : IAsyncDisposable, IDisposable
{
    public const int DefaultHookPort = 47821;
    private readonly WorkspacePaths _paths;
    private readonly IReadOnlyList<AgentLogSource> _sources;
    private readonly bool _watchProcesses;
    private readonly int _hookPort;
    private readonly AgentSessionTracker _tracker = new();
    private readonly AgentHookServer _hookServer;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _ioGate = new();
    private readonly object _stateGate = new();
    private readonly Dictionary<string, AgentTaskState> _lastStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _offsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _partials = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _processPids = new();
    private Task? _loop;
    private int _tick;
    private volatile bool _notify;
    public string? LastError { get; private set; }
    /// <summary>会话初次进入“等待确认”或“失败”阶段时触发，用于托盘/Toast 提醒（回放历史与启动扫描不触发）。</summary>
    public event Action<AgentSession>? NeedsAttention;
    public bool IsRunning => _loop is { IsCompleted: false };
    public int HookPort => _hookServer.Port != 0 ? _hookServer.Port : _hookPort;
    public bool HookListening => _hookServer.IsRunning;
    public string? HookError => _hookServer.LastError;
    public int WatchedSourceCount => _sources.Count(s => Directory.Exists(s.Directory));

    public AgentMonitorService(
        WorkspacePaths paths,
        IEnumerable<AgentLogSource>? sources = null,
        int hookPort = DefaultHookPort,
        bool watchProcesses = true,
        int pollMilliseconds = 1200)
    {
        _paths = paths;
        _sources = sources?.ToList() ?? AgentLogSources.Defaults();
        _watchProcesses = watchProcesses;
        _hookPort = hookPort;
        PollMilliseconds = pollMilliseconds;
        _hookServer = new AgentHookServer(hookPort, OnHookEvent);
    }

    public int PollMilliseconds { get; set; }

    public async Task StartAsync()
    {
        Directory.CreateDirectory(_paths.AgentsDir);
        LoadPersistedActivity();
        await _hookServer.StartAsync().ConfigureAwait(false);
        SeedRecentLogs();
        TailBridgeEvents();
        _notify = true;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private void OnHookEvent(AgentEvent ev)
    {
        Apply(ev);
    }

    private void Apply(AgentEvent ev)
    {
        var session = _tracker.Apply(ev);
        if (session is null) return;
        if (ev.Source != "process")
        {
            try { AppendActivity(ev); } catch { /* 落盘失败不影响内存看板 */ }
        }

        var key = session.Agent + ":" + session.SessionId;
        AgentTaskState previous;
        bool hadPrevious;
        lock (_stateGate)
        {
            hadPrevious = _lastStates.TryGetValue(key, out previous);
            _lastStates[key] = session.State;
        }
        var alertState = session.State is AgentTaskState.WaitingForApproval or AgentTaskState.Failed;
        if (_notify && alertState && (!hadPrevious || previous != session.State))
        {
            try { NeedsAttention?.Invoke(session.Clone()); } catch { /* 提醒失败不影响采集 */ }
        }
    }

    private void AppendActivity(AgentEvent ev)
    {
        lock (_ioGate)
        {
            Directory.CreateDirectory(_paths.AgentsDir);
            var line = JsonSerializer.Serialize(ev) + "\n";
            File.AppendAllText(_paths.AgentActivityFile, line, new UTF8Encoding(false));
        }
    }

    private void LoadPersistedActivity()
    {
        try
        {
            if (!File.Exists(_paths.AgentActivityFile)) return;
            foreach (var line in TailLines(_paths.AgentActivityFile, 256 * 1024).TakeLast(400))
            {
                try
                {
                    var ev = JsonSerializer.Deserialize<AgentEvent>(line);
                    // 超过 12 小时的历史事件不再回放，避免陈旧“运行中/等待确认”长期滞留看板
                    if (ev is not null && DateTimeOffset.Now - ev.Ts <= TimeSpan.FromHours(12)) _tracker.Apply(ev);
                }
                catch (JsonException) { /* 损坏行忽略 */ }
            }
        }
        catch (Exception ex) { LastError = ex.Message; }
    }

    private static IEnumerable<string> TailLines(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, fs.Length - maxBytes);
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        if (start > 0) reader.ReadLine();
        while (reader.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) yield return line;
    }

    /// <summary>启动回放只读最近 12 小时内仍有写入的日志，避免把历史会话复活成“运行中”。</summary>
    private static bool IsRecentlyActive(string file)
    {
        try { return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) <= TimeSpan.FromHours(12); }
        catch { return false; }
    }

    private void SeedRecentLogs()
    {
        try
        {
            foreach (var source in _sources)
            {
                if (!Directory.Exists(source.Directory)) continue;
                foreach (var file in EnumerateLogFiles(source).Where(IsRecentlyActive).Take(12))
                {
                    if (IsUnderAgents(file)) continue;
                    foreach (var line in TailLines(file, 64 * 1024).TakeLast(60))
                    {
                        var ev = AgentLogParser.ParseLine(line, source.Agent);
                        if (ev is not null) _tracker.Apply(ev);
                    }
                    _offsets[file] = new FileInfo(file).Length;
                }
            }
        }
        catch (Exception ex) { LastError = ex.Message; }
    }

    private IEnumerable<string> EnumerateLogFiles(AgentLogSource source)
    {
        try
        {
            var option = source.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            return Directory.EnumerateFiles(source.Directory, source.Pattern, option)
                .Select(f => { try { return new FileInfo(f); } catch { return null; } })
                .Where(f => f is not null)
                .OrderByDescending(f => f!.LastWriteTimeUtc)
                .Select(f => f!.FullName)
                .Take(30)
                .ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private bool IsUnderAgents(string path)
    {
        try { return Path.GetFullPath(path).StartsWith(Path.GetFullPath(_paths.AgentsDir), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                TailBridgeEvents();
                ScanLogs();
                if (_watchProcesses && _tick % 4 == 0) ScanProcesses();
                _tick++;
                LastError = null;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
            try { await Task.Delay(PollMilliseconds, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void TailBridgeEvents()
    {
        var path = _paths.AgentBridgeEventsFile;
        if (!File.Exists(path)) return;
        TailFile(path, 2 * 1024 * 1024, line =>
        {
            AgentEvent? ev = null;
            try { ev = JsonSerializer.Deserialize<AgentEvent>(line); } catch (JsonException) { }
            if (ev is not null)
            {
                if (string.IsNullOrWhiteSpace(ev.Source)) ev.Source = "bridge";
                Apply(ev);
            }
        });
    }

    private void ScanLogs()
    {
        foreach (var source in _sources)
        {
            if (!Directory.Exists(source.Directory)) continue;
            foreach (var file in EnumerateLogFiles(source))
            {
                if (IsUnderAgents(file)) continue;
                // 首次发现的旧日志直接跳过（不建 offset、不读取）；已跟踪的文件继续增量 tail
                if (!IsTracked(file) && !IsRecentlyActive(file)) continue;
                TailFile(file, 1024 * 1024, line =>
                {
                    var ev = AgentLogParser.ParseLine(line, source.Agent);
                    if (ev is not null) Apply(ev);
                });
            }
        }
    }

    private bool IsTracked(string path)
    {
        lock (_ioGate) return _offsets.ContainsKey(path);
    }

    private void TailFile(string path, int maxInitialBytes, Action<string> handleLine)
    {
        lock (_ioGate)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return;
                if (!_offsets.TryGetValue(path, out var offset))
                {
                    // 新发现的大文件只读取尾部，避免首次扫描把历史全量灌入
                    offset = Math.Max(0, info.Length - maxInitialBytes);
                    _offsets[path] = offset;
                    if (offset > 0)
                    {
                        using var skip = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        skip.Seek(offset, SeekOrigin.Begin);
                        using var sr = new StreamReader(skip, Encoding.UTF8);
                        sr.ReadLine();
                        offset = skip.Position;
                        _offsets[path] = offset;
                    }
                }
                if (info.Length < offset)
                {
                    offset = 0;
                    _offsets[path] = 0;
                    _partials.Remove(path);
                }
                if (info.Length == offset) return;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[Math.Min(4 * 1024 * 1024, info.Length - offset)];
                var read = fs.Read(buffer, 0, buffer.Length);
                if (read <= 0) return;
                _offsets[path] = offset + read;
                var text = Encoding.UTF8.GetString(buffer, 0, read);
                _partials.TryGetValue(path, out var partial);
                text = (partial ?? string.Empty) + text;
                var lines = text.Split('\n');
                var complete = lines.Length - 1;
                var last = lines[^1];
                if (last.Length > 64 * 1024) { last = string.Empty; complete = lines.Length; }
                for (var i = 0; i < complete; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    if (line.Length > 0) handleLine(line);
                }
                if (string.IsNullOrEmpty(last)) _partials.Remove(path);
                else _partials[path] = last;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (Exception ex) { LastError = ex.Message; }
        }
    }

    private void ScanProcesses()
    {
        var alive = new HashSet<int>();
        foreach (var kind in new[] { AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Cursor, AgentKind.GeminiCli, AgentKind.Windsurf, AgentKind.OpenCode })
        {
            var name = kind.ProcessName();
            if (name.Length == 0) continue;
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            foreach (var process in processes)
            {
                using (process)
                {
                    var pid = process.Id;
                    if (pid == Environment.ProcessId) continue;
                    alive.Add(pid);
                    var title = name + " (PID " + pid + ")";
                    Apply(new AgentEvent
                    {
                        Ts = DateTimeOffset.Now,
                        Source = "process",
                        Agent = kind,
                        SessionId = "proc-" + pid,
                        Type = "heartbeat",
                        Title = title,
                        Message = "进程存活（未识别到日志事件）"
                    });
                }
            }
        }
        foreach (var oldPid in _processPids.Where(pid => !alive.Contains(pid)).ToList())
        {
            // 进程退出：把对应兜底会话收敛到已完成
            Apply(new AgentEvent
            {
                Ts = DateTimeOffset.Now,
                Source = "process",
                Agent = AgentKindFromPid(oldPid),
                SessionId = "proc-" + oldPid,
                Type = "stop",
                Title = "PID " + oldPid
            });
        }
        _processPids.Clear();
        foreach (var pid in alive) _processPids.Add(pid);
    }

    private AgentKind AgentKindFromPid(int pid) =>
        _tracker.GetSnapshot().FirstOrDefault(s => s.SessionId == "proc-" + pid)?.Agent ?? AgentKind.Generic;

    public IReadOnlyList<AgentSession> GetSessions() => _tracker.GetSnapshot();

    public AgentMonitorStatus GetStatus() => new(
        HookListening,
        HookPort,
        HookError,
        WatchedSourceCount,
        _sources.Count,
        LastError,
        IsRunning);

    public void Clear()
    {
        _tracker.Clear();
        lock (_stateGate) _lastStates.Clear();
        lock (_ioGate)
        {
            try { if (File.Exists(_paths.AgentActivityFile)) File.Delete(_paths.AgentActivityFile); } catch { }
            _offsets.Remove(_paths.AgentActivityFile);
            _partials.Remove(_paths.AgentActivityFile);
        }
    }

    public void Dispose()
    {
        _notify = false;
        try { _cts.Cancel(); } catch { }
        try { _loop?.Wait(800); } catch { }
        try { _hookServer.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _notify = false;
        try { _cts.Cancel(); } catch { }
        if (_loop is not null) { try { await Task.WhenAny(_loop, Task.Delay(1200)).ConfigureAwait(false); } catch { } }
        await _hookServer.DisposeAsync().ConfigureAwait(false);
        try { _cts.Dispose(); } catch { }
    }
}

public sealed record AgentMonitorStatus(
    bool HookListening,
    int HookPort,
    string? HookError,
    int WatchedSources,
    int ConfiguredSources,
    string? LastError,
    bool Running);

/// <summary>托管桥事件落盘器：在数据目录 agents/bridge-events.jsonl 追加一行事件，供看板 tailer 实时读取。</summary>
public static class AgentEventSpool
{
    private static readonly object Gate = new();

    public static void AppendBridge(WorkspacePaths paths, AgentEvent ev)
    {
        try
        {
            ev.Source = "bridge";
            lock (Gate)
            {
                Directory.CreateDirectory(paths.AgentsDir);
                var line = JsonSerializer.Serialize(ev) + "\n";
                File.AppendAllText(paths.AgentBridgeEventsFile, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 事件上报失败不得影响桥接协议转发
        }
    }
}
