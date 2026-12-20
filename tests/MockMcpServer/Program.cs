using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpWorkbench.MockServer;

/// <summary>测试用 MCP stdio 服务：支持正常协议、故障模式、分页、取消、子进程树。</summary>
internal static class Program
{
    private static readonly object OutLock = new();
    private static readonly StreamWriter Out = new(Console.OpenStandardOutput(), new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    private static readonly StreamWriter Err = new(Console.OpenStandardError(), new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    private static readonly ConcurrentDictionary<long, CancellationTokenSource> InFlight = new();
    private static readonly List<string> Tools = new() { "echo", "add", "spawn_child", "whoami", "sleep", "fail" };
    private static readonly int ParentPid = Environment.ProcessId;
    private static int _paginated;

    private static async Task<int> Main(string[] args)
    {
        var mode = GetArg(args, "--mode") ?? "normal";
        if (mode == "child-sleeper")
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (mode == "tree")
        {
            SpawnSleeperAndRecord();
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (mode == "hang")
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (mode == "exit-immediately") return 3;
        if (mode == "bad-json")
        {
            Out.WriteLine("this is not json");
            await Task.Delay(200);
            return 0;
        }

        if (Environment.GetEnvironmentVariable("MOCK_STDERR_START") == "1")
            WriteErr($"stderr: mock-mcp-server boot pid={ParentPid}");
        var leaked = Environment.GetEnvironmentVariable("MOCK_SECRET");
        if (!string.IsNullOrEmpty(leaked) && Environment.GetEnvironmentVariable("MOCK_SECRET_STDERR") == "1")
            WriteErr($"stderr: leaked MOCK_SECRET={leaked}");

        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 8192, leaveOpen: true);
        try
        {
            while (true)
            {
                var line = await input.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException) { continue; }
                if (node is not JsonObject obj) continue;

                var method = obj["method"]?.GetValue<string>();
                if (method is null) continue;

                if (method == "notifications/cancelled")
                {
                    var rid = obj["params"]?["requestId"];
                    if (rid is not null && long.TryParse(rid.ToString(), out var cancelId) && InFlight.TryGetValue(cancelId, out var cts))
                        cts.Cancel();
                    continue;
                }
                if (!obj.TryGetPropertyValue("id", out var idNode) || idNode is null) continue;
                var id = idNode.DeepClone();
                var parameters = obj["params"]?.DeepClone() as JsonObject;
                if (method == "initialize") { HandleInitialize(id, parameters, mode); continue; }
                if (method == "tools/list") { HandleToolsList(id, mode); continue; }
                if (method == "tools/call") { _ = Task.Run(() => HandleToolsCallAsync(id, parameters, mode)); continue; }
                if (method == "ping") { WriteResponse(id, new JsonObject()); continue; }
                WriteError(id, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex)
        {
            WriteErr("stderr: fatal " + ex.Message);
            return 1;
        }
        return 0;
    }

    private static void HandleInitialize(JsonNode id, JsonObject? parameters, string mode)
    {
        if (mode == "fail-init")
        {
            WriteError(id, -32000, "mock initialize refused");
            return;
        }
        var requested = parameters?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18";
        WriteResponse(id, new JsonObject
        {
            ["protocolVersion"] = requested,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = "mock-mcp-server", ["version"] = "1.0.0" }
        });
    }

    private static void HandleToolsList(JsonNode id, string mode)
    {
        if (mode == "slow-tools")
        {
            Thread.Sleep(Timeout.Infinite);
            return;
        }
        var paginate = Environment.GetEnvironmentVariable("MOCK_PAGINATE") == "1";
        var page = Interlocked.Increment(ref _paginated);
        var definitions = new Dictionary<string, JsonObject>
        {
            ["echo"] = ToolDef("echo", "Echo input text", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Text to echo" } },
                ["required"] = new JsonArray("text")
            }),
            ["add"] = ToolDef("add", "Add two numbers", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["a"] = new JsonObject { ["type"] = "number" },
                    ["b"] = new JsonObject { ["type"] = "number" }
                },
                ["required"] = new JsonArray("a", "b")
            }),
            ["spawn_child"] = ToolDef("spawn_child", "Spawn a sleeping child process in the same job and return PIDs", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject()
            }),
            ["whoami"] = ToolDef("whoami", "Return process info", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
            ["sleep"] = ToolDef("sleep", "Sleep for N milliseconds (cancellable)", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["ms"] = new JsonObject { ["type"] = "integer" } },
                ["required"] = new JsonArray("ms")
            }),
            ["fail"] = ToolDef("fail", "Always returns isError", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() })
        };

        var result = new JsonObject();
        if (paginate)
        {
            if (page == 1)
            {
                result["tools"] = new JsonArray(definitions["echo"].DeepClone());
                result["nextCursor"] = "page2";
            }
            else
            {
                var rest = new JsonArray();
                foreach (var name in Tools.Skip(1)) rest.Add(definitions[name].DeepClone());
                result["tools"] = rest;
            }
        }
        else
        {
            var all = new JsonArray();
            foreach (var name in Tools) all.Add(definitions[name].DeepClone());
            result["tools"] = all;
        }
        WriteResponse(id, result);
    }

    private static JsonObject ToolDef(string name, string description, JsonObject schema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema
    };

    private static async Task HandleToolsCallAsync(JsonNode id, JsonObject? parameters, string mode)
    {
        var tool = parameters?["name"]?.GetValue<string>() ?? string.Empty;
        var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
        long requestId = 0;
        if (id is JsonValue value && value.TryGetValue<long>(out var numeric)) requestId = numeric;
        var cts = new CancellationTokenSource();
        InFlight[requestId] = cts;
        try
        {
            switch (tool)
            {
                case "echo":
                {
                    var text = arguments["text"]?.ToString() ?? string.Empty;
                    WriteErr($"stderr: echo handler received {text.Length} chars");
                    await Task.Delay(10, cts.Token);
                    WriteToolText(id, "echo: " + text);
                    break;
                }
                case "add":
                {
                    var a = arguments["a"]?.GetValue<double>() ?? 0;
                    var b = arguments["b"]?.GetValue<double>() ?? 0;
                    WriteToolText(id, (a + b).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                }
                case "spawn_child":
                {
                    var childPid = SpawnSleeper(out _);
                    var payload = new JsonObject { ["parent"] = ParentPid, ["child"] = childPid };
                    WriteToolText(id, payload.ToJsonString());
                    break;
                }
                case "whoami":
                {
                    var payload = new JsonObject
                    {
                        ["pid"] = ParentPid,
                        ["cwd"] = Environment.CurrentDirectory,
                        ["mode"] = mode
                    };
                    WriteToolText(id, payload.ToJsonString());
                    break;
                }
                case "sleep":
                {
                    var ms = arguments["ms"]?.GetValue<int>() ?? 1000;
                    ms = Math.Clamp(ms, 0, 120000);
                    try
                    {
                        await Task.Delay(ms, cts.Token);
                        WriteToolText(id, $"slept {ms}ms");
                    }
                    catch (OperationCanceledException)
                    {
                        WriteError(id, -32800, "Request cancelled");
                    }
                    break;
                }
                case "fail":
                    WriteResponse(id, new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "boom from mock" }),
                        ["isError"] = true
                    });
                    break;
                default:
                    WriteError(id, -32602, $"Unknown tool: {tool}");
                    break;
            }
        }
        catch (Exception ex)
        {
            WriteError(id, -32603, "mock tool failed: " + ex.Message);
        }
        finally
        {
            InFlight.TryRemove(requestId, out _);
            cts.Dispose();
        }
    }

    private static int SpawnSleeper(out Process process)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add("child-sleeper");
        process = Process.Start(psi) ?? throw new InvalidOperationException("failed to spawn child");
        return process.Id;
    }

    private static void SpawnSleeperAndRecord()
    {
        var childPid = SpawnSleeper(out _);
        var file = Environment.GetEnvironmentVariable("MOCK_PID_FILE");
        if (!string.IsNullOrEmpty(file))
        {
            var content = $"parent={ParentPid}\nchild={childPid}\n";
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, file, overwrite: true);
        }
    }

    private static void WriteToolText(JsonNode id, string text)
    {
        WriteResponse(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = false
        });
    }

    private static void WriteResponse(JsonNode id, JsonObject result)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result
        };
        WriteLine(message);
    }

    private static void WriteError(JsonNode id, int code, string message)
    {
        var err = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };
        WriteLine(err);
    }

    private static void WriteLine(JsonObject obj)
    {
        var json = obj.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        lock (OutLock) Out.WriteLine(json);
    }

    private static void WriteErr(string text)
    {
        lock (OutLock) Err.WriteLine(text);
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}
