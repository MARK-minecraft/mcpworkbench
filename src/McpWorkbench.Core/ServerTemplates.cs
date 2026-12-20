using System.Text;

namespace McpWorkbench.Core;

/// <summary>内置常用 MCP 服务模板：用于“从模板新建”，生成默认停用的草稿，保存前由用户确认并补充路径或凭据。</summary>
public sealed record ServerTemplate(
    string Id,
    string Name,
    string Category,
    string Description,
    TransportKind Transport,
    string Command,
    IReadOnlyList<string> Args,
    string Url = "",
    string DocsHint = "")
{
    public ServerDefinition CreateServer(string? name = null)
    {
        var server = new ServerDefinition
        {
            Name = string.IsNullOrWhiteSpace(name) ? Name : name!.Trim(),
            Description = string.Empty,
            Transport = Transport,
            Command = Command,
            Args = Args.ToList(),
            Url = Url,
            Enabled = false
        };
        server.Normalize();
        server.RiskTags = RiskEngine.Assess(server).Tags.ToList();
        return server;
    }
}

public static class ServerTemplateCatalog
{
    public static IReadOnlyList<ServerTemplate> All { get; } = new List<ServerTemplate>
    {
        new(
            "filesystem",
            "Filesystem",
            "文件与系统",
            "官方参考服务：在指定目录内读写文件、搜索与列出目录。请把参数中的示例目录改成你允许访问的工作目录。",
            TransportKind.Stdio,
            "npx",
            new[] { "-y", "@modelcontextprotocol/server-filesystem", @"C:\MCP\Workspace" },
            DocsHint: "npx -y @modelcontextprotocol/server-filesystem <允许访问的目录>"),
        new(
            "fetch",
            "Fetch",
            "网络与检索",
            "官方参考服务：抓取网页并转换为 Markdown，便于模型阅读。需要本机已安装 uv（Python）。",
            TransportKind.Stdio,
            "uvx",
            new[] { "mcp-server-fetch" },
            DocsHint: "uvx mcp-server-fetch"),
        new(
            "time",
            "Time",
            "实用工具",
            "官方参考服务：查询当前时间并进行时区换算。需要本机已安装 uv（Python）。",
            TransportKind.Stdio,
            "uvx",
            new[] { "mcp-server-time" },
            DocsHint: "uvx mcp-server-time"),
        new(
            "memory",
            "Memory",
            "数据与知识",
            "官方参考服务：基于知识图谱的持久记忆，用于跨会话保存实体与关系。",
            TransportKind.Stdio,
            "npx",
            new[] { "-y", "@modelcontextprotocol/server-memory" },
            DocsHint: "npx -y @modelcontextprotocol/server-memory"),
        new(
            "sequential-thinking",
            "Sequential Thinking",
            "推理与规划",
            "官方参考服务：把复杂问题拆成可修订的逐步思考链。",
            TransportKind.Stdio,
            "npx",
            new[] { "-y", "@modelcontextprotocol/server-sequential-thinking" },
            DocsHint: "npx -y @modelcontextprotocol/server-sequential-thinking"),
        new(
            "everything",
            "Everything (Demo)",
            "测试与演示",
            "官方演示服务：包含工具、资源、提示词与进度通知等完整协议特性，适合在测试台验证连接。",
            TransportKind.Stdio,
            "npx",
            new[] { "-y", "@modelcontextprotocol/server-everything" },
            DocsHint: "npx -y @modelcontextprotocol/server-everything"),
        new(
            "git",
            "Git",
            "文件与系统",
            "官方参考服务：读取与操作本地 Git 仓库（状态、差异、提交、日志等）。请把路径改成你的仓库目录。",
            TransportKind.Stdio,
            "uvx",
            new[] { "mcp-server-git", "--repository", @"C:\MCP\Repository" },
            DocsHint: "uvx mcp-server-git --repository <仓库路径>"),
        new(
            "remote-http",
            "Remote MCP (Streamable HTTP)",
            "远程服务",
            "远程 Streamable HTTP 服务模板：保存前请把 URL 替换为真实端点，并在请求头中补充所需的 Authorization 等机密。",
            TransportKind.StreamableHttp,
            "",
            Array.Empty<string>(),
            Url: "https://your-mcp-server.example/mcp",
            DocsHint: "https://<host>/mcp")
    };

    public static ServerTemplate? Find(string id) =>
        All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Windows 风格命令行拆分：支持引号包裹的参数、空参数与反斜杠转义，用于“从命令行快速添加”。</summary>
public static class CommandLineParser
{
    public static bool TryParse(string? line, out string command, out List<string> args, out string error)
    {
        command = string.Empty;
        args = new List<string>();
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
        {
            error = "命令行不能为空";
            return false;
        }

        var tokens = new List<string>();
        var current = new StringBuilder();
        var hasToken = false;
        var inQuotes = false;
        var i = 0;
        var text = line!.Trim();
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\')
            {
                var slashStart = i;
                while (i < text.Length && text[i] == '\\') i++;
                var count = i - slashStart;
                if (i < text.Length && text[i] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 1)
                    {
                        current.Append('"');
                        hasToken = true;
                        i++;
                    }
                    else
                    {
                        i++;
                        if (inQuotes && i < text.Length && text[i] == '"')
                        {
                            current.Append('"');
                            hasToken = true;
                            i++;
                        }
                        else
                        {
                            inQuotes = !inQuotes;
                            hasToken = true;
                        }
                    }
                }
                else
                {
                    current.Append('\\', count);
                    hasToken = true;
                }
                continue;
            }
            if (c == '"')
            {
                hasToken = true;
                if (inQuotes && i + 1 < text.Length && text[i + 1] == '"')
                {
                    current.Append('"');
                    i += 2;
                    continue;
                }
                inQuotes = !inQuotes;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                i++;
                continue;
            }
            current.Append(c);
            hasToken = true;
            i++;
        }

        if (inQuotes)
        {
            error = "命令行引号未闭合";
            return false;
        }
        if (hasToken) tokens.Add(current.ToString());
        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
        {
            error = "未找到可执行命令";
            return false;
        }
        command = tokens[0];
        args = tokens.Skip(1).ToList();
        return true;
    }

    /// <summary>把粘贴的一行命令转为默认停用的 stdio 服务草稿；名称为空时取可执行文件名。</summary>
    public static ServerDefinition? ToServerDraft(string? name, string? line, out string error)
    {
        if (!TryParse(line, out var command, out var args, out error)) return null;
        var serverName = (name ?? string.Empty).Trim();
        if (serverName.Length == 0)
        {
            serverName = System.IO.Path.GetFileNameWithoutExtension(command);
            if (string.IsNullOrWhiteSpace(serverName)) serverName = "MCP Server";
        }
        var server = new ServerDefinition
        {
            Name = serverName,
            Transport = TransportKind.Stdio,
            Command = command,
            Args = args,
            Enabled = false
        };
        server.Normalize();
        server.RiskTags = RiskEngine.Assess(server).Tags.ToList();
        return server;
    }
}
