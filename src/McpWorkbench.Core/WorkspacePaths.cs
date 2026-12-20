using System.Text;

namespace McpWorkbench.Core;

/// <summary>数据目录布局。默认 %LOCALAPPDATA%\McpWorkbench\，测试可用 MCPWB_DATA_DIR 覆盖。</summary>
public sealed class WorkspacePaths
{
    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "workbench.db");
    public string LogsDir => Path.Combine(Root, "logs");
    public string BackupsDir => Path.Combine(Root, "backups");
    public string ExportBackupRoot => Path.Combine(BackupsDir, "exports");
    public string TestBenchLogDir => Path.Combine(LogsDir, "testbench");
    public string BridgeLogDir => Path.Combine(LogsDir, "bridge");
    public string ExportAuditFile => Path.Combine(LogsDir, "audit-export.jsonl");
    public string WorkbenchLogFile => Path.Combine(LogsDir, "workbench.log");
    public string AgentsDir => Path.Combine(Root, "agents");
    public string AgentBridgeEventsFile => Path.Combine(AgentsDir, "bridge-events.jsonl");
    public string AgentActivityFile => Path.Combine(AgentsDir, "activity.jsonl");

    public WorkspacePaths(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("数据目录不能为空", nameof(root));
        Root = Path.GetFullPath(root);
    }

    public static WorkspacePaths Resolve(string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return new WorkspacePaths(overrideDirectory);
        var env = Environment.GetEnvironmentVariable("MCPWB_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return new WorkspacePaths(env);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
        return new WorkspacePaths(Path.Combine(local, "McpWorkbench"));
    }

    public string ExportBackupDirectory(HostType host) => Path.Combine(ExportBackupRoot, host.ToKey());

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(BackupsDir);
        Directory.CreateDirectory(ExportBackupRoot);
        Directory.CreateDirectory(TestBenchLogDir);
        Directory.CreateDirectory(BridgeLogDir);
        Directory.CreateDirectory(AgentsDir);
    }
}

public static class BridgeLocator
{
    public const string ExeName = "mcpwb-bridge.exe";

    /// <summary>导出时写入配置的桥接命令。与 McpWorkbench.exe / mcpwb-bridge.exe 同目录。</summary>
    public static string DefaultBridgePath(string? baseDirectory = null)
    {
        var dir = baseDirectory ?? AppContext.BaseDirectory;
        return Path.Combine(dir, ExeName);
    }
}

public sealed class WorkbenchLog
{
    private readonly string _path;
    private readonly object _gate = new();

    public WorkbenchLog(WorkspacePaths paths, string? fileName = null)
    {
        Directory.CreateDirectory(paths.LogsDir);
        _path = Path.Combine(paths.LogsDir, string.IsNullOrWhiteSpace(fileName) ? "workbench.log" : fileName);
    }

    public string FilePath => _path;

    public void Info(string message, params string?[] secrets) => Write("INFO", message, null, secrets);

    public void Warn(string message, params string?[] secrets) => Write("WARN", message, null, secrets);

    public void Error(string message, Exception? ex = null, params string?[] secrets) => Write("ERROR", message, ex, secrets);

    private void Write(string level, string message, Exception? ex, string?[] secrets)
    {
        try
        {
            var body = ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}";
            var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{level}] {Redaction.Scrub(body, secrets)}{Environment.NewLine}";
            lock (_gate)
            {
                File.AppendAllText(_path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 日志失败不应影响主流程
        }
    }
}
