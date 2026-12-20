using System.Text;
using System.Text.Json;

namespace McpWorkbench.Core;

public sealed class DraftServer
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public TransportKind Transport { get; set; } = TransportKind.Stdio;
    public string Command { get; set; } = string.Empty;
    public List<string> Args { get; set; } = new();
    public string Cwd { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public List<ConfigEntry> Env { get; set; } = new();
    public List<ConfigEntry> Headers { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public List<string> Warnings { get; set; } = new();

    public RiskAssessment Risk => RiskEngine.Assess(Transport, Command, Args, Cwd, Url,
        Env.Select(e => (e.Key, e.Value, e.IsSecret)),
        Headers.Select(e => (e.Key, e.Value, e.IsSecret)));

    public ServerDefinition ToServer(string? id = null, string? nameOverride = null)
    {
        var server = new ServerDefinition
        {
            Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id!,
            Name = string.IsNullOrWhiteSpace(nameOverride) ? Name : nameOverride!,
            Description = Description,
            Transport = Transport,
            Command = Command,
            Args = new List<string>(Args),
            Cwd = Cwd,
            Url = Url,
            Env = Env.Select(e => e.Clone()).ToList(),
            Headers = Headers.Select(e => e.Clone()).ToList(),
            Enabled = Enabled,
            ToolAllowList = new List<string>(),
            ToolDenyList = new List<string>(),
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now
        };
        server.Normalize();
        server.RiskTags = RiskEngine.Assess(server).Tags.ToList();
        return server;
    }

    public static DraftServer FromServer(ServerDefinition server) => new()
    {
        Name = server.Name,
        Description = server.Description,
        Transport = server.Transport,
        Command = server.Command,
        Args = new List<string>(server.Args),
        Cwd = server.Cwd,
        Url = server.Url,
        Env = server.Env.Select(e => e.Clone()).ToList(),
        Headers = server.Headers.Select(e => e.Clone()).ToList(),
        Enabled = server.Enabled
    };
}

public sealed class ImportParseResult
{
    public string Format { get; set; } = string.Empty;
    public List<DraftServer> Servers { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public bool Success => Servers.Count > 0;
}

/// <summary>解析宿主配置片段。兼容 mcpServers 与 servers 两种 schema，允许 JSONC 注释与尾逗号。</summary>
public static class ImportParser
{
    public const string McpServersSchema = "mcpServers";
    public const string ServersSchema = "servers";

    public static ImportParseResult Parse(string json)
    {
        var result = new ImportParseResult();
        if (string.IsNullOrWhiteSpace(json))
        {
            result.Errors.Add("JSON 内容为空");
            return result;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            result.Errors.Add($"JSON 解析失败：{ex.Message}");
            return result;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                result.Errors.Add("根节点必须是 JSON 对象");
                return result;
            }

            if (!TryGetServersNode(doc.RootElement, out var serversNode, out var schema))
            {
                result.Errors.Add("未找到 mcpServers 或 servers 节点");
                return result;
            }
            result.Format = schema;

            if (serversNode.ValueKind != JsonValueKind.Object)
            {
                result.Errors.Add($"{schema} 节点必须是对象");
                return result;
            }

            foreach (var prop in serversNode.EnumerateObject())
            {
                var name = prop.Name.Trim();
                if (name.Length == 0)
                {
                    result.Warnings.Add("忽略名称为空的服务条目");
                    continue;
                }
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    result.Errors.Add($"[{name}] 配置不是对象，已跳过");
                    continue;
                }

                var draft = ParseServer(name, prop.Value, result.Errors, result.Warnings);
                if (draft is not null) result.Servers.Add(draft);
            }
        }

        if (result.Servers.Count == 0 && result.Errors.Count == 0)
            result.Errors.Add("配置中没有任何服务");
        return result;
    }

    private static bool TryGetServersNode(JsonElement root, out JsonElement node, out string schema)
    {
        foreach (var candidate in new[] { "mcpServers", "servers" })
        {
            if (root.TryGetProperty(candidate, out node) && node.ValueKind == JsonValueKind.Object)
            {
                schema = candidate;
                return true;
            }
        }
        foreach (var prop in root.EnumerateObject())
        {
            if ((prop.Name.Equals("mcpServers", StringComparison.OrdinalIgnoreCase) ||
                 prop.Name.Equals("servers", StringComparison.OrdinalIgnoreCase)) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                node = prop.Value;
                schema = prop.Name.Equals("mcpServers", StringComparison.OrdinalIgnoreCase) ? "mcpServers" : "servers";
                return true;
            }
        }
        node = default;
        schema = string.Empty;
        return false;
    }

    private static TransportKind InferTransport(string command, string url)
    {
        if (!string.IsNullOrWhiteSpace(command) || string.IsNullOrWhiteSpace(url)) return TransportKind.Stdio;
        // 只给了 url：路径以 /sse 结尾按旧版 SSE 处理，其余按当前远程 MCP 主流的 Streamable HTTP 处理
        var path = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ? uri.AbsolutePath : url.Trim();
        return path.TrimEnd('/').EndsWith("/sse", StringComparison.OrdinalIgnoreCase)
            ? TransportKind.Sse
            : TransportKind.StreamableHttp;
    }

    private static DraftServer? ParseServer(string name, JsonElement obj, List<string> errors, List<string> warnings)
    {
        var draft = new DraftServer { Name = name };
        if (TryGetString(obj, "description", out var description)) draft.Description = description;
        if (TryGetBool(obj, "enabled", out var enabled)) draft.Enabled = enabled;
        else if (TryGetBool(obj, "disabled", out var disabled)) draft.Enabled = !disabled;

        var typeRaw = GetString(obj, "type") ?? GetString(obj, "transport");
        var url = GetString(obj, "url") ?? GetString(obj, "serverUrl") ?? string.Empty;
        var command = GetString(obj, "command") ?? string.Empty;

        var transport = TransportKind.Stdio;
        if (!string.IsNullOrWhiteSpace(typeRaw))
        {
            switch (typeRaw.Trim().ToLowerInvariant())
            {
                case "stdio":
                case "local":
                    transport = TransportKind.Stdio;
                    break;
                case "sse":
                    transport = TransportKind.Sse;
                    break;
                case "http":
                case "https":
                case "streamable-http":
                case "streamable_http":
                case "streamablehttp":
                    transport = TransportKind.StreamableHttp;
                    break;
                default:
                    warnings.Add($"[{name}] 未知传输类型 {typeRaw}，按配置推断");
                    transport = InferTransport(command, url);
                    break;
            }
        }
        else
        {
            transport = InferTransport(command, url);
        }

        draft.Transport = transport;
        if (transport != TransportKind.Stdio)
        {
            draft.Url = url.Trim();
            if (draft.Url.Length == 0)
            {
                errors.Add($"[{name}] {transport.DisplayName()} 服务缺少 url，已跳过");
                return null;
            }
            if (!Uri.TryCreate(draft.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                warnings.Add($"[{name}] URL 不是 http/https 地址：{draft.Url}");
            ReadEntries(obj, "headers", draft.Headers);
        }
        else
        {
            draft.Command = command.Trim();
            if (draft.Command.Length == 0)
            {
                errors.Add($"[{name}] stdio 服务缺少 command，已跳过");
                return null;
            }
            if (TryGetString(obj, "cwd", out var cwd)) draft.Cwd = cwd;
            if (obj.TryGetProperty("args", out var argsNode))
            {
                if (argsNode.ValueKind == JsonValueKind.Array)
                {
                    foreach (var arg in argsNode.EnumerateArray())
                    {
                        if (arg.ValueKind == JsonValueKind.String) draft.Args.Add(arg.GetString() ?? string.Empty);
                        else warnings.Add($"[{name}] args 中存在非字符串元素，已忽略");
                    }
                }
                else
                {
                    warnings.Add($"[{name}] args 不是数组，已忽略");
                }
            }
            ReadEntries(obj, "env", draft.Env);
        }

        return draft;
    }

    public static List<ConfigEntry> ReadEntries(JsonElement obj, string propertyName, List<ConfigEntry>? target = null)
    {
        target ??= new List<ConfigEntry>();
        if (!obj.TryGetProperty(propertyName, out var node) || node.ValueKind != JsonValueKind.Object) return target;
        foreach (var prop in node.EnumerateObject())
        {
            var key = prop.Name.Trim();
            if (key.Length == 0) continue;
            var value = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                JsonValueKind.Null => string.Empty,
                _ => prop.Value.GetRawText()
            };
            target.Add(new ConfigEntry(key, value, SecretHeuristics.IsSecretKey(key)));
        }
        return target;
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var node)) return null;
        return node.ValueKind switch
        {
            JsonValueKind.String => node.GetString(),
            JsonValueKind.Null => null,
            _ => node.ToString()
        };
    }

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        value = GetString(obj, name) ?? string.Empty;
        return obj.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String;
    }

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!obj.TryGetProperty(name, out var node)) return false;
        if (node.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (node.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }
}

public enum ConflictAction
{
    Overwrite,
    Skip,
    Rename
}

public sealed class ImportPlanItem
{
    public DraftServer Draft { get; set; } = new();
    public string OriginalName { get; set; } = string.Empty;
    public string FinalName { get; set; } = string.Empty;
    public bool Conflict { get; set; }
    public string? ExistingServerId { get; set; }
    public ConflictAction Action { get; set; } = ConflictAction.Overwrite;
    public string RenameSuggestion { get; set; } = string.Empty;
    public RiskAssessment Risk => Draft.Risk;
}

public static class ImportPlanner
{
    public static List<ImportPlanItem> BuildPlan(IEnumerable<DraftServer> drafts, IEnumerable<ServerDefinition> existing)
    {
        var existingList = existing.ToList();
        var byName = new Dictionary<string, ServerDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in existingList)
        {
            if (!byName.ContainsKey(server.Name)) byName[server.Name] = server;
        }

        var planned = new List<ImportPlanItem>();
        var takenNames = new HashSet<string>(existingList.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var pendingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var draft in drafts)
        {
            var name = draft.Name.Trim();
            byName.TryGetValue(name, out var existingServer);
            var inConflict = existingServer is not null || pendingNames.Contains(name);
            var item = new ImportPlanItem
            {
                Draft = draft,
                OriginalName = name,
                FinalName = name,
                Conflict = inConflict,
                ExistingServerId = existingServer?.Id,
                Action = inConflict ? ConflictAction.Overwrite : ConflictAction.Overwrite,
                RenameSuggestion = SuggestUniqueName(name, takenNames.Concat(pendingNames))
            };
            planned.Add(item);
            pendingNames.Add(name);
        }
        return planned;
    }

    public static string SuggestUniqueName(string baseName, IEnumerable<string> taken)
    {
        var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        var stem = string.IsNullOrWhiteSpace(baseName) ? "server" : baseName.Trim();
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{stem}-{i}";
            if (!set.Contains(candidate)) return candidate;
        }
        return $"{stem}-{Guid.NewGuid():N}"[..24];
    }

    /// <summary>按当前选择生成最终写入的服务器定义。改名项会动态避让重名。</summary>
    public static List<ServerDefinition> ResolveServers(
        IReadOnlyList<ImportPlanItem> items,
        IReadOnlyList<ServerDefinition> existing,
        DateTimeOffset now)
    {
        var taken = new HashSet<string>(existing.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var createdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ServerDefinition>();
        var byId = existing.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var byName = existing.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (item.Action == ConflictAction.Skip) continue;
            ServerDefinition? original = null;
            // 只有“覆盖”才继承既有服务的 Id/创建时间/策略；改名与新增都生成新 Id
            if (item.Action == ConflictAction.Overwrite)
            {
                if (item.ExistingServerId is not null) byId.TryGetValue(item.ExistingServerId, out original);
                if (original is null) byName.TryGetValue(item.OriginalName, out original);
            }

            string finalName;
            if (item.Conflict && item.Action == ConflictAction.Rename)
            {
                var baseName = string.IsNullOrWhiteSpace(item.RenameSuggestion) ? item.OriginalName : item.RenameSuggestion;
                finalName = baseName;
                if (taken.Contains(finalName) || createdNames.Contains(finalName))
                {
                    var available = taken.Concat(createdNames).ToList();
                    finalName = SuggestUniqueName(item.OriginalName, available);
                }
                // 如果用户手动填写的名称仍撞车，则继续追加序号
                if (createdNames.Contains(finalName) || (taken.Contains(finalName) && !string.Equals(finalName, original?.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    finalName = SuggestUniqueName(finalName, taken.Concat(createdNames));
                }
            }
            else
            {
                finalName = item.OriginalName;
            }

            var id = original?.Id ?? Guid.NewGuid().ToString("N");
            var server = item.Draft.ToServer(id, finalName);
            server.CreatedAt = original?.CreatedAt ?? now;
            server.UpdatedAt = now;
            // 覆盖时保留原有策略配置
            if (original is not null && item.Action == ConflictAction.Overwrite)
            {
                server.ToolAllowList = new List<string>(original.ToolAllowList);
                server.ToolDenyList = new List<string>(original.ToolDenyList);
            }
            server.Normalize();
            server.RiskTags = RiskEngine.Assess(server).Tags.ToList();
            result.Add(server);
            taken.Add(finalName);
            createdNames.Add(finalName);
        }
        return result;
    }
}

public sealed class HostConfigFile
{
    public HostType Host { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Scope { get; set; } = "user";
    public bool Exists { get; set; }
    public int ServerCount { get; set; }
    public string Error { get; set; } = string.Empty;
}

/// <summary>只读扫描已知宿主的 MCP 配置文件，绝不写入。</summary>
public static class HostPathScanner
{
    public static IReadOnlyList<HostConfigFile> Discover(
        string? workspaceDir = null,
        string? userProfile = null,
        string? appData = null)
    {
        userProfile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        appData ??= Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var workspace = string.IsNullOrWhiteSpace(workspaceDir) ? Environment.CurrentDirectory : workspaceDir!;
        var result = new List<HostConfigFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(HostType host, string scope, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path);
            if (!seen.Add(full)) return;
            var file = new HostConfigFile
            {
                Host = host,
                DisplayName = host.DisplayName(),
                Path = full,
                Scope = scope
            };
            if (File.Exists(full))
            {
                file.Exists = true;
                try
                {
                    var parsed = ImportParser.Parse(File.ReadAllText(full, Encoding.UTF8));
                    file.ServerCount = parsed.Servers.Count;
                    file.Error = parsed.Errors.FirstOrDefault() ?? string.Empty;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    file.Error = ex.Message;
                }
            }
            result.Add(file);
        }

        Add(HostType.ClaudeDesktop, "user", Path.Combine(appData, "Claude", "claude_desktop_config.json"));
        Add(HostType.Cursor, "user", Path.Combine(userProfile, ".cursor", "mcp.json"));
        Add(HostType.Cursor, "workspace", Path.Combine(workspace, ".cursor", "mcp.json"));
        Add(HostType.VSCode, "workspace", Path.Combine(workspace, ".vscode", "mcp.json"));
        Add(HostType.Windsurf, "user", Path.Combine(userProfile, ".codeium", "windsurf", "mcp_config.json"));

        return result
            .OrderByDescending(f => f.Exists)
            .ThenBy(f => f.Host)
            .ThenBy(f => f.Scope)
            .ToList();
    }
}
