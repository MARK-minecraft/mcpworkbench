using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace McpWorkbench.Core;

/// <summary>
/// 生成用于排障的脱敏诊断报告（JSON）。只包含版本、环境、路径、数量、风险分布与最近校验摘要；
/// 绝不包含命令、参数、URL、请求头、环境变量、机密值或日志正文。
/// </summary>
public sealed class DiagnosticsService
{
    private readonly IWorkbenchRepository _repo;
    private readonly IReadOnlyExportTargetRepository _targets;
    private readonly WorkspacePaths _paths;

    public DiagnosticsService(IWorkbenchRepository repo, IReadOnlyExportTargetRepository targets, WorkspacePaths paths)
    {
        _repo = repo;
        _targets = targets;
        _paths = paths;
    }

    public async Task<string> BuildJsonAsync(string appVersion, CancellationToken ct = default)
    {
        var servers = await _repo.GetAllServersAsync(ct).ConfigureAwait(false);
        var snapshots = await _repo.GetSnapshotsAsync(ct).ConfigureAwait(false);
        var runs = await _repo.GetValidationRunsAsync(5, ct).ConfigureAwait(false);
        var latestItems = await _repo.GetLatestValidationItemsAsync(ct).ConfigureAwait(false);
        var targets = await _targets.GetExportTargetsAsync(ct).ConfigureAwait(false);
        var latestByServer = latestItems
            .GroupBy(i => i.ServerId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CompletedAt).First());

        var serverRows = servers
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s =>
            {
                var risk = RiskEngine.Assess(s);
                latestByServer.TryGetValue(s.Id, out var last);
                return new
                {
                    name = s.Name,
                    transport = s.Transport.ToKey(),
                    enabled = s.Enabled,
                    riskLevel = risk.Level.ToString().ToLowerInvariant(),
                    riskScore = risk.Score,
                    riskTags = risk.Tags.Select(t => t.ToKey()).ToArray(),
                    argCount = s.Args.Count,
                    envCount = s.Env.Count,
                    secretEnvCount = s.Env.Count(e => e.IsSecret),
                    headerCount = s.Headers.Count,
                    secretHeaderCount = s.Headers.Count(h => h.IsSecret),
                    hasCwd = !string.IsNullOrWhiteSpace(s.Cwd),
                    toolAllowCount = s.ToolAllowList.Count,
                    toolDenyCount = s.ToolDenyList.Count,
                    lastValidation = last is null
                        ? null
                        : new
                        {
                            status = last.Status.ToKey(),
                            latencyMs = last.LatencyMs,
                            toolCount = last.ToolCount,
                            completedAt = last.CompletedAt.ToString("O")
                        }
                };
            })
            .ToList();

        var db = _paths.DatabasePath;
        var dbInfo = File.Exists(db)
            ? new FileInfo(db)
            : null;
        var report = new
        {
            schema = "mcpwb-diagnostics/1",
            generatedAt = DateTimeOffset.Now.ToString("O"),
            appVersion,
            environment = new
            {
                os = RuntimeInformation.OSDescription,
                runtime = RuntimeInformation.FrameworkDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                culture = System.Globalization.CultureInfo.CurrentUICulture.Name,
                effectiveLanguage = Localization.Current,
                dataDir = _paths.Root,
                databaseExists = dbInfo is not null,
                databaseBytes = dbInfo?.Length ?? 0,
                logsDir = _paths.LogsDir
            },
            summary = new
            {
                totalServers = servers.Count,
                enabledServers = servers.Count(s => s.Enabled),
                highRisk = servers.Count(s => RiskEngine.Assess(s).Level == RiskLevel.High),
                mediumRisk = servers.Count(s => RiskEngine.Assess(s).Level == RiskLevel.Medium),
                lowRisk = servers.Count(s => RiskEngine.Assess(s).Level == RiskLevel.Low),
                byTransport = new Dictionary<string, int>
                {
                    ["stdio"] = servers.Count(s => s.Transport == TransportKind.Stdio),
                    ["sse"] = servers.Count(s => s.Transport == TransportKind.Sse),
                    ["streamable-http"] = servers.Count(s => s.Transport == TransportKind.StreamableHttp)
                },
                snapshotCount = snapshots.Count,
                latestSnapshot = snapshots.Count == 0
                    ? null
                    : new
                    {
                        id = snapshots[0].Id,
                        createdAt = snapshots[0].CreatedAt.ToString("O"),
                        serverCount = snapshots[0].ServerCount
                    },
                exportTargetCount = targets.Count,
                enabledExportTargetCount = targets.Count(t => t.Enabled)
            },
            servers = serverRows,
            recentValidationRuns = runs.Select(r => new
            {
                id = r.Id,
                startedAt = r.StartedAt.ToString("O"),
                finishedAt = r.FinishedAt.ToString("O"),
                total = r.Total,
                okCount = r.OkCount,
                failedCount = r.FailedCount,
                durationMs = r.DurationMs
            }).ToList(),
            exportTargets = targets.Select(t => new
            {
                host = t.Host.ToKey(),
                hostName = t.Host.DisplayName(),
                enabled = t.Enabled,
                managed = t.Managed,
                scope = t.Scope,
                path = t.Path
            }).ToList()
        };

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        return JsonSerializer.Serialize(report, options);
    }

    public async Task<string> ExportAsync(string outputPath, string appVersion, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("诊断报告输出路径不能为空", nameof(outputPath));
        var json = await BuildJsonAsync(appVersion, ct).ConfigureAwait(false);
        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(full, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return full;
    }
}
