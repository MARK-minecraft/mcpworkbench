using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpWorkbench.Core;

public sealed class ExportOptions
{
    public ExportMode Mode { get; set; } = ExportMode.Compat;
    public string BridgeCommandPath { get; set; } = string.Empty;
}

public sealed class HostEntryBuild
{
    public JsonObject? Entry { get; set; }
    public string? Warning { get; set; }
}

public interface IHostAdapter
{
    HostType Host { get; }
    string RootKey { get; }
    HostEntryBuild BuildEntry(ServerDefinition server, ExportOptions options);
    JsonObject BuildDocument(JsonObject? existingRoot, IReadOnlyList<ServerDefinition> servers, ExportOptions options, List<string> warnings);
}

public abstract class HostAdapterBase : IHostAdapter
{
    public abstract HostType Host { get; }
    public abstract string RootKey { get; }
    protected abstract bool EmitsType { get; }
    protected virtual string RemoteUrlProperty => "url";

    public HostEntryBuild BuildEntry(ServerDefinition server, ExportOptions options)
    {
        var managed = options.Mode == ExportMode.Managed;
        if (server.Transport != TransportKind.Stdio)
        {
            var remote = new JsonObject();
            var isSse = server.Transport == TransportKind.Sse;
            if (EmitsType) remote["type"] = isSse ? "sse" : "http";
            remote[RemoteUrlProperty] = server.Url;
            AddEntries(remote, "headers", server.Headers);
            return new HostEntryBuild
            {
                Entry = remote,
                Warning = managed
                    ? $"[{server.Name}] {server.Transport.DisplayName()} 远程服务没有本地子进程，托管模式下仍以直连地址导出"
                    : null
            };
        }

        var entry = new JsonObject();
        if (EmitsType) entry["type"] = "stdio";
        if (managed)
        {
            // 托管模式：配置里只保留桥接程序与 server id，真实命令、参数与机密全部从主库读取
            entry["command"] = options.BridgeCommandPath;
            entry["args"] = new JsonArray("--server", server.Id);
        }
        else
        {
            entry["command"] = server.Command;
            entry["args"] = new JsonArray(server.Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
            AddEntries(entry, "env", server.Env);
            if (!string.IsNullOrWhiteSpace(server.Cwd)) entry["cwd"] = server.Cwd;
        }
        return new HostEntryBuild { Entry = entry };
    }

    public JsonObject BuildDocument(JsonObject? existingRoot, IReadOnlyList<ServerDefinition> servers, ExportOptions options, List<string> warnings)
    {
        var root = existingRoot is null ? new JsonObject() : (JsonObject)existingRoot.DeepClone();
        var map = new JsonObject();
        foreach (var server in servers
                     .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(s => s.Name, StringComparer.Ordinal))
        {
            var build = BuildEntry(server, options);
            if (build.Warning is not null) warnings.Add(build.Warning);
            if (build.Entry is not null) map[server.Name] = build.Entry;
        }
        root[RootKey] = map;
        return root;
    }

    private static void AddEntries(JsonObject parent, string propertyName, IEnumerable<ConfigEntry> entries)
    {
        var ordered = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Key))
            .GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0) return;
        var obj = new JsonObject();
        foreach (var item in ordered) obj[item.Key] = item.Value;
        parent[propertyName] = obj;
    }
}

public sealed class ClaudeDesktopAdapter : HostAdapterBase
{
    public override HostType Host => HostType.ClaudeDesktop;
    public override string RootKey => "mcpServers";
    protected override bool EmitsType => false;
}

public sealed class CursorAdapter : HostAdapterBase
{
    public override HostType Host => HostType.Cursor;
    public override string RootKey => "mcpServers";
    protected override bool EmitsType => true;
}

public sealed class VSCodeAdapter : HostAdapterBase
{
    public override HostType Host => HostType.VSCode;
    public override string RootKey => "servers";
    protected override bool EmitsType => true;
}

public sealed class WindsurfAdapter : HostAdapterBase
{
    public override HostType Host => HostType.Windsurf;
    public override string RootKey => "mcpServers";
    protected override bool EmitsType => false;
    protected override string RemoteUrlProperty => "serverUrl";
}

public static class HostAdapterRegistry
{
    private static readonly IReadOnlyDictionary<HostType, IHostAdapter> Adapters = new Dictionary<HostType, IHostAdapter>
    {
        [HostType.ClaudeDesktop] = new ClaudeDesktopAdapter(),
        [HostType.Cursor] = new CursorAdapter(),
        [HostType.VSCode] = new VSCodeAdapter(),
        [HostType.Windsurf] = new WindsurfAdapter()
    };

    public static IHostAdapter Get(HostType host) => Adapters[host];
    public static IReadOnlyCollection<IHostAdapter> All => Adapters.Values.ToList();
}

public static class ExportJson
{
    public static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Serialize(JsonObject root) => root.ToJsonString(WriteOptions) + "\n";

    public static JsonObject? ParseObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        return node as JsonObject ?? throw new ExportException("目标文件根节点不是 JSON 对象");
    }
}

public static class DefaultExportTargets
{
    public static List<ExportTarget> Build(string? workspaceDir = null, string? userProfile = null, string? appData = null)
    {
        userProfile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        appData ??= Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var workspace = string.IsNullOrWhiteSpace(workspaceDir) ? Environment.CurrentDirectory : workspaceDir!;
        return new List<ExportTarget>
        {
            new() { Id = "default-claude", Host = HostType.ClaudeDesktop, Path = Path.Combine(appData, "Claude", "claude_desktop_config.json"), Scope = "user", Enabled = false },
            new() { Id = "default-cursor", Host = HostType.Cursor, Path = Path.Combine(userProfile, ".cursor", "mcp.json"), Scope = "user", Enabled = false },
            new() { Id = "default-vscode", Host = HostType.VSCode, Path = Path.Combine(workspace, ".vscode", "mcp.json"), Scope = "workspace", Enabled = false },
            new() { Id = "default-windsurf", Host = HostType.Windsurf, Path = Path.Combine(userProfile, ".codeium", "windsurf", "mcp_config.json"), Scope = "user", Enabled = false }
        };
    }
}

public sealed class ExportException : Exception
{
    public ExportException(string message) : base(message) { }
    public ExportException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ExportCancelledException : Exception
{
    public ExportCancelledException(string message) : base(message) { }
}

public sealed class ExportRiskInfo
{
    public string ServerName { get; set; } = string.Empty;
    public RiskLevel Level { get; set; }
    public List<RiskTag> Tags { get; set; } = new();
    public List<string> Reasons { get; set; } = new();
    public string TagsText => string.Join(" · ", Tags.Select(t => t.DisplayName()));
}

public sealed class ExportPreview
{
    public ExportTarget Target { get; set; } = new();
    public bool TargetExists { get; set; }
    public bool TargetEnabled { get; set; }
    public string MaskedOldText { get; set; } = string.Empty;
    public string MaskedNewText { get; set; } = string.Empty;
    public List<DiffLine> DiffLines { get; set; } = new();
    public bool HasChanges { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<ExportRiskInfo> HighRiskServers { get; set; } = new();
    public List<string> ExportedServerNames { get; set; } = new();
    public int ExportedCount { get; set; }
    public bool RequiresHighRiskConfirmation => HighRiskServers.Count > 0;
}

public sealed class ExportResult
{
    public ExportTarget Target { get; set; } = new();
    public string OutputPath { get; set; } = string.Empty;
    public string? BackupPath { get; set; }
    public bool Skipped { get; set; }
    public bool Changed { get; set; }
    public int Bytes { get; set; }
    public int ServerCount { get; set; }
    public bool HighRiskConfirmed { get; set; }
    public DateTimeOffset CompletedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// 单向导出服务。只依赖只读仓储（IReadOnlyServerRepository / IReadOnlyExportTargetRepository），
/// 管线：只读仓储 → 规范化服务器 → HostAdapter → 确定性 JSON → 原子替换。
/// 审计写入独立 JSONL 文件（IExportAuditSink），导出全程不写主库。
/// </summary>
public sealed class ExportService
{
    private readonly WorkspacePaths _paths;
    private readonly IReadOnlyServerRepository _servers;
    private readonly IReadOnlyExportTargetRepository _targets;
    private readonly IExportAuditSink _audit;
    private readonly IRiskConfirmation _confirmation;
    private readonly string _bridgePath;
    private readonly WorkbenchLog? _log;

    public ExportService(
        WorkspacePaths paths,
        IReadOnlyServerRepository servers,
        IReadOnlyExportTargetRepository targets,
        IExportAuditSink audit,
        IRiskConfirmation confirmation,
        string? bridgePath = null,
        WorkbenchLog? log = null)
    {
        _paths = paths;
        _servers = servers;
        _targets = targets;
        _audit = audit;
        _confirmation = confirmation;
        _bridgePath = string.IsNullOrWhiteSpace(bridgePath) ? BridgeLocator.DefaultBridgePath() : bridgePath!;
        _log = log;
    }

    public string BridgePath => _bridgePath;

    public async Task<ExportPreview> PreviewAsync(string targetId, string maskStyle = "dots_tail", CancellationToken ct = default)
    {
        var target = await _targets.GetExportTargetAsync(targetId, ct).ConfigureAwait(false)
                     ?? throw new ExportException("导出目标不存在");
        var allServers = (await _servers.GetAllServersAsync(ct).ConfigureAwait(false)).ToList();
        var exported = allServers.Where(s => s.Enabled).ToList();
        var state = BuildState(target, allServers, exported, maskStyle);
        var preview = new ExportPreview
        {
            Target = target,
            TargetExists = state.Exists,
            TargetEnabled = target.Enabled,
            MaskedOldText = state.MaskedOldText,
            MaskedNewText = state.MaskedNewText,
            DiffLines = TextDiff.Unified(state.MaskedOldText, state.MaskedNewText),
            HasChanges = !(state.Exists && state.ExistingBytes.AsSpan().SequenceEqual(state.NewBytes)),
            Warnings = state.Warnings,
            HighRiskServers = state.HighRisk.Select(s =>
            {
                var risk = RiskEngine.Assess(s);
                return new ExportRiskInfo
                {
                    ServerName = s.Name,
                    Level = risk.Level,
                    Tags = risk.Tags.ToList(),
                    Reasons = risk.Reasons.ToList()
                };
            }).ToList(),
            ExportedServerNames = exported.Select(s => s.Name).ToList(),
            ExportedCount = exported.Count
        };
        if (!target.Enabled) preview.Warnings.Insert(0, "目标当前处于停用状态，导出前请先启用");
        return preview;
    }

    public async Task<ExportResult> ExportAsync(string targetId, CancellationToken ct = default)
    {
        var target = await _targets.GetExportTargetAsync(targetId, ct).ConfigureAwait(false)
                     ?? throw new ExportException("导出目标不存在");
        if (!target.Enabled) throw new ExportException("导出目标已停用，未执行导出");

        var allServers = (await _servers.GetAllServersAsync(ct).ConfigureAwait(false)).ToList();
        var exported = allServers.Where(s => s.Enabled).ToList();
        var state = BuildState(target, allServers, exported, "dots_tail");

        var highRisk = state.HighRisk;
        var highRiskConfirmed = false;
        if (highRisk.Count > 0)
        {
            var request = new RiskConfirmationRequest
            {
                Operation = "export",
                Verb = "导出",
                Target = target.Path,
                Message = $"即将导出 {highRisk.Count} 个高风险服务到 {target.Host.DisplayName()} 配置。请确认你了解这些服务的本地命令、文件或网络访问风险。",
                Servers = highRisk.ToList(),
                Assessments = highRisk.Select(RiskEngine.Assess).ToList()
            };
            var confirmed = await _confirmation.ConfirmAsync(request, ct).ConfigureAwait(false);
            if (!confirmed)
            {
                await _audit.WriteAsync(BuildExportAudit(AuditEvents.ExportHighRiskDenied, target, new
                {
                    serverCount = exported.Count,
                    highRisk = highRisk.Select(s => s.Name).ToArray(),
                    outputPath = target.Path
                }), ct).ConfigureAwait(false);
                throw new ExportCancelledException("已取消导出：未确认高风险");
            }
            highRiskConfirmed = true;
            await _audit.WriteAsync(BuildExportAudit(AuditEvents.ExportHighRiskConfirmed, target, new
            {
                serverCount = exported.Count,
                highRisk = highRisk.Select(s => new { name = s.Name, level = RiskEngine.Assess(s).Level.ToString(), tags = RiskEngine.Assess(s).Tags.Select(t => t.ToKey()).ToArray() }).ToArray(),
                outputPath = target.Path
            }), ct).ConfigureAwait(false);
        }

        if (state.Exists && state.ExistingBytes.AsSpan().SequenceEqual(state.NewBytes))
        {
            await _audit.WriteAsync(BuildExportAudit(AuditEvents.ExportSkipped, target, new
            {
                serverCount = exported.Count,
                outputPath = target.Path,
                bytes = state.NewBytes.Length,
                highRiskConfirmed
            }), ct).ConfigureAwait(false);
            return new ExportResult
            {
                Target = target,
                OutputPath = state.OutputPath,
                Skipped = true,
                Changed = false,
                Bytes = state.NewBytes.Length,
                ServerCount = exported.Count,
                HighRiskConfirmed = highRiskConfirmed
            };
        }

        var (backupPath, bytes) = await AtomicWriteAsync(state, ct).ConfigureAwait(false);
        await _audit.WriteAsync(BuildExportAudit(AuditEvents.ExportCompleted, target, new
        {
            serverCount = exported.Count,
            servers = exported.Select(s => s.Name).ToArray(),
            outputPath = state.OutputPath,
            backupPath,
            bytes,
            highRiskConfirmed
        }), ct).ConfigureAwait(false);
        _log?.Info($"导出完成：{target.Host.DisplayName()} → {state.OutputPath}（{exported.Count} 个服务，{bytes} 字节）");

        return new ExportResult
        {
            Target = target,
            OutputPath = state.OutputPath,
            BackupPath = backupPath,
            Skipped = false,
            Changed = true,
            Bytes = bytes,
            ServerCount = exported.Count,
            HighRiskConfirmed = highRiskConfirmed
        };
    }

    private ExportState BuildState(ExportTarget target, List<ServerDefinition> allServers, List<ServerDefinition> exported, string maskStyle)
    {
        if (string.IsNullOrWhiteSpace(target.Path)) throw new ExportException("导出目标路径为空");
        string outputPath;
        try
        {
            outputPath = Path.GetFullPath(target.Path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ExportException($"导出目标路径无效：{ex.Message}", ex);
        }

        var options = new ExportOptions
        {
            Mode = target.Managed ? ExportMode.Managed : ExportMode.Compat,
            BridgeCommandPath = _bridgePath
        };
        var adapter = HostAdapterRegistry.Get(target.Host);

        var exists = File.Exists(outputPath);
        var existingRaw = exists ? ReadTextShared(outputPath) : string.Empty;
        JsonObject? existingRoot;
        try
        {
            existingRoot = ExportJson.ParseObject(existingRaw);
        }
        catch (JsonException ex)
        {
            throw new ExportException($"目标文件不是有效 JSON：{outputPath}（{ex.Message}）", ex);
        }

        var warnings = new List<string>();
        var actualRoot = adapter.BuildDocument(existingRoot, exported, options, warnings);
        if (target.Managed && exported.Any(s => s.Transport == TransportKind.Stdio) && !File.Exists(_bridgePath))
        {
            warnings.Add($"桥接程序不存在：{_bridgePath}；导出后宿主将无法启动托管服务，请先完成构建或发布");
        }
        var newText = ExportJson.Serialize(actualRoot);
        var newBytes = new UTF8Encoding(false).GetBytes(newText);
        var existingBytes = exists ? File.ReadAllBytes(outputPath) : Array.Empty<byte>();

        // 预览用脱敏文档：旧文件与候选新文件中的所有机密值都只显示掩码后的形态
        var secretKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in allServers)
        {
            foreach (var entry in server.Env.Concat(server.Headers).Where(e => e.IsSecret))
                secretKeys.Add(entry.Key);
        }
        var maskedOldRoot = MaskExistingDocument(existingRoot, adapter.RootKey, secretKeys, maskStyle);
        var maskedServers = exported.Select(s => MaskServerForPreview(s, maskStyle)).ToList();
        var maskedNewRoot = adapter.BuildDocument(maskedOldRoot, maskedServers, options, new List<string>());
        var maskedOldText = exists ? ExportJson.Serialize(maskedOldRoot ?? new JsonObject()) : string.Empty;
        var maskedNewText = ExportJson.Serialize(maskedNewRoot);

        return new ExportState
        {
            Target = target,
            OutputPath = outputPath,
            Exists = exists,
            ExistingBytes = existingBytes,
            NewBytes = newBytes,
            MaskedOldText = maskedOldText,
            MaskedNewText = maskedNewText,
            Warnings = warnings,
            HighRisk = exported.Where(s => RiskEngine.Assess(s).Level == RiskLevel.High).ToList()
        };
    }

    private static string ReadTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static ServerDefinition MaskServerForPreview(ServerDefinition server, string maskStyle)
    {
        var clone = server.Clone();
        foreach (var entry in clone.Env.Concat(clone.Headers))
        {
            if (entry.IsSecret) entry.Value = Masking.Format(entry.Value, maskStyle);
        }
        return clone;
    }

    private static JsonObject? MaskExistingDocument(JsonObject? existingRoot, string rootKey, HashSet<string> secretKeys, string maskStyle)
    {
        if (existingRoot is null) return null;
        var clone = (JsonObject)existingRoot.DeepClone();
        if (clone[rootKey] is not JsonObject servers) return clone;
        foreach (var (_, serverNode) in servers)
        {
            if (serverNode is not JsonObject server) continue;
            foreach (var sectionName in new[] { "env", "headers" })
            {
                if (server[sectionName] is not JsonObject section) continue;
                foreach (var prop in section.ToList())
                {
                    if (prop.Value is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
                    if (secretKeys.Contains(prop.Key) || SecretHeuristics.IsSecretKey(prop.Key))
                        section[prop.Key] = Masking.Format(text, maskStyle);
                }
            }
        }
        return clone;
    }

    private async Task<(string? BackupPath, int Bytes)> AtomicWriteAsync(ExportState state, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(state.OutputPath);
        if (string.IsNullOrWhiteSpace(directory)) throw new ExportException("导出目标路径缺少目录");
        Directory.CreateDirectory(directory);

        string? backupPath = null;
        string? tempPath = null;
        try
        {
            if (state.Exists)
            {
                var backupDir = _paths.ExportBackupDirectory(state.Target.Host);
                Directory.CreateDirectory(backupDir);
                var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff");
                backupPath = Path.Combine(backupDir, $"{stamp}.json");
                var suffix = 1;
                while (File.Exists(backupPath))
                    backupPath = Path.Combine(backupDir, $"{stamp}-{suffix++}.json");
                File.Copy(state.OutputPath, backupPath, overwrite: false);
            }

            tempPath = Path.Combine(directory, $".{Path.GetFileName(state.OutputPath)}.mcpwb-{Guid.NewGuid():N}.tmp");
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            {
                await fs.WriteAsync(state.NewBytes, ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(state.OutputPath))
                File.Replace(tempPath, state.OutputPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, state.OutputPath);
            tempPath = null;
            return (backupPath, state.NewBytes.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ExportException($"写入目标文件失败：{ex.Message}", ex);
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 清理失败不掩盖原始错误 */ }
            }
        }
    }

    private static AuditEntry BuildExportAudit(string eventName, ExportTarget target, object detail) => new()
    {
        Ts = DateTimeOffset.Now,
        Event = eventName,
        Level = eventName.Contains("denied", StringComparison.OrdinalIgnoreCase) ? "warn" : "info",
        DetailJson = JsonSerializer.Serialize(detail, JsonDefaults.Compact),
        Source = "export"
    };

    private sealed class ExportState
    {
        public ExportTarget Target { get; set; } = new();
        public string OutputPath { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public byte[] ExistingBytes { get; set; } = Array.Empty<byte>();
        public byte[] NewBytes { get; set; } = Array.Empty<byte>();
        public string MaskedOldText { get; set; } = string.Empty;
        public string MaskedNewText { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = new();
        public List<ServerDefinition> HighRisk { get; set; } = new();
    }
}
