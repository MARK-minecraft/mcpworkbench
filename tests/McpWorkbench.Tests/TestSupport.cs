using McpWorkbench.Core;
using McpWorkbench.Data;
using McpWorkbench.Runtime;

namespace McpWorkbench.Tests;

public sealed class TempDirectory : IDisposable
{
    public string Path { get; }

    public TempDirectory(string prefix = "mcpwb-test")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(80); }
            catch (UnauthorizedAccessException) { Thread.Sleep(80); }
        }
    }
}

public sealed class RecordingConfirmation : IRiskConfirmation
{
    public bool Result { get; set; } = true;
    public List<RiskConfirmationRequest> Requests { get; } = new();

    public Task<bool> ConfirmAsync(RiskConfirmationRequest request, CancellationToken ct = default)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(Result);
    }
}

public sealed class TestWorkspace : IAsyncDisposable
{
    public TempDirectory Temp { get; }
    public WorkspacePaths Paths { get; }
    public WorkbenchDatabase Db { get; }
    public ISecretProtector Protector { get; }
    public WorkbenchRepository Repo { get; }
    public ExportTargetRepository ExportTargets { get; }
    public SqliteAuditRepository AuditRepo { get; }
    public JsonlExportAuditSink ExportAudit { get; }
    public RecordingConfirmation Confirmation { get; } = new();
    public SnapshotService Snapshots { get; }
    public ServerService Servers { get; }
    public ImportService Import { get; }
    public ValidationService Validation { get; }
    public McpServerProbe Probe { get; } = new();
    public ExportService Exports { get; }

    private TestWorkspace(TempDirectory temp)
    {
        Temp = temp;
        Paths = new WorkspacePaths(temp.Path);
        Paths.EnsureCreated();
        Db = new WorkbenchDatabase(Paths);
        // 使用真实的 DPAPI 保护器：桥接进程是独立 exe，需要能解密主库中的机密
        Protector = new DpapiSecretProtector();
        Repo = new WorkbenchRepository(Db, Protector);
        ExportTargets = new ExportTargetRepository(Db);
        AuditRepo = new SqliteAuditRepository(Db);
        ExportAudit = new JsonlExportAuditSink(Paths);
        Snapshots = new SnapshotService(Repo, Protector, AuditRepo);
        Servers = new ServerService(Repo, AuditRepo, Snapshots, Confirmation);
        Import = new ImportService(Repo, Snapshots, AuditRepo);
        Validation = new ValidationService(Repo, Probe, AuditRepo);
        Exports = new ExportService(Paths, Repo, ExportTargets, ExportAudit, Confirmation);
    }

    public static async Task<TestWorkspace> CreateAsync()
    {
        var temp = new TempDirectory();
        var ws = new TestWorkspace(temp);
        await ws.Db.InitializeAsync();
        return ws;
    }

    public async ValueTask DisposeAsync()
    {
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { /* 忽略 */ }
        await Task.Delay(30);
        Temp.Dispose();
    }
}

public static class TestPaths
{
    public static string MockServerExe => Path.Combine(AppContext.BaseDirectory, "mock-mcp-server.exe");
    public static string BridgeExe => Path.Combine(AppContext.BaseDirectory, "mcpwb-bridge.exe");
    public static string TestHostExe => Path.Combine(AppContext.BaseDirectory, "mcpwb-testhost.exe");

    public static string Require(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"测试依赖文件不存在：{path}");
        return path;
    }
}

public static class TestServers
{
    public static ServerDefinition Mock(string name = "mock", string mode = "normal", IEnumerable<ConfigEntry>? env = null, string suffix = "")
    {
        var server = new ServerDefinition
        {
            Name = name,
            Description = "mock server",
            Transport = TransportKind.Stdio,
            Command = TestPaths.MockServerExe,
            Args = new List<string> { "--mode", mode },
            Env = env?.Select(e => e.Clone()).ToList() ?? new List<ConfigEntry>(),
            Enabled = true
        };
        if (!string.IsNullOrEmpty(suffix)) server.Description += suffix;
        server.Normalize();
        server.RiskTags = RiskEngine.Assess(server).Tags.ToList();
        return server;
    }

    public static ServerDefinition LowRiskStdio(string name, string command = "node", params string[] args) => new()
    {
        Name = name,
        Transport = TransportKind.Stdio,
        Command = command,
        Args = args.ToList(),
        Enabled = true
    };

    public static ServerDefinition Sse(string name, string url, params ConfigEntry[] headers) => new()
    {
        Name = name,
        Transport = TransportKind.Sse,
        Url = url,
        Headers = headers.ToList(),
        Enabled = true
    };

    public static ServerDefinition StreamableHttp(string name, string url, params ConfigEntry[] headers) => new()
    {
        Name = name,
        Transport = TransportKind.StreamableHttp,
        Url = url,
        Headers = headers.ToList(),
        Enabled = true
    };
}

public static class TestUtil
{
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs = 4000, int pollMs = 50)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(pollMs);
        }
        Assert.True(await condition(), $"条件在 {timeoutMs} ms 内未满足");
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000, int pollMs = 50)
    {
        await WaitUntilAsync(() => Task.FromResult(condition()), timeoutMs, pollMs);
    }

    public static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static void KillProcessAndWait(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            p.Kill(entireProcessTree: false);
            p.WaitForExit(3000);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }
}
