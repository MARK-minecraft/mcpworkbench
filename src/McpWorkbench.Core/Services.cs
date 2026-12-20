using System.Diagnostics;
using System.Text.Json;

namespace McpWorkbench.Core;

public sealed class WorkbenchSettings
{
    public int RequestTimeoutSeconds { get; set; } = 15;
    public int ValidationTimeoutSeconds { get; set; } = 10;
    public string MaskStyle { get; set; } = "dots_tail";
    public bool AutoSnapshotBeforeDelete { get; set; } = true;
    /// <summary>更新清单 updates.json 的地址；留空表示未配置更新源。</summary>
    public string UpdateFeedUrl { get; set; } = string.Empty;
    /// <summary>界面语言：system（跟随系统）/ zh-CN / en-US；重启后生效。</summary>
    public string Language { get; set; } = Localization.SystemDefault;
}

public sealed class SettingsService
{
    private readonly ISettingsStore _store;

    public SettingsService(ISettingsStore store)
    {
        _store = store;
    }

    public async Task<WorkbenchSettings> LoadAsync(CancellationToken ct = default)
    {
        var all = await _store.GetAllAsync(ct).ConfigureAwait(false);
        var s = new WorkbenchSettings();
        if (all.TryGetValue(SettingsKeys.RequestTimeoutSeconds, out var rt) && int.TryParse(rt, out var requestTimeout))
            s.RequestTimeoutSeconds = Math.Clamp(requestTimeout, 1, 300);
        if (all.TryGetValue(SettingsKeys.ValidationTimeoutSeconds, out var vt) && int.TryParse(vt, out var validationTimeout))
            s.ValidationTimeoutSeconds = Math.Clamp(validationTimeout, 1, 120);
        if (all.TryGetValue(SettingsKeys.MaskStyle, out var style) && (style == "tail_only" || style == "dots_tail"))
            s.MaskStyle = style;
        if (all.TryGetValue(SettingsKeys.AutoSnapshotBeforeDelete, out var auto) && bool.TryParse(auto, out var autoSnapshot))
            s.AutoSnapshotBeforeDelete = autoSnapshot;
        if (all.TryGetValue(SettingsKeys.UpdateFeedUrl, out var feed))
            s.UpdateFeedUrl = feed ?? string.Empty;
        if (all.TryGetValue(SettingsKeys.Language, out var language) && Localization.IsValidSetting(language))
            s.Language = language!;
        return s;
    }

    public async Task SaveAsync(WorkbenchSettings settings, CancellationToken ct = default)
    {
        var normalized = new WorkbenchSettings
        {
            RequestTimeoutSeconds = Math.Clamp(settings.RequestTimeoutSeconds, 1, 300),
            ValidationTimeoutSeconds = Math.Clamp(settings.ValidationTimeoutSeconds, 1, 120),
            MaskStyle = settings.MaskStyle == "tail_only" ? "tail_only" : "dots_tail",
            AutoSnapshotBeforeDelete = true,
            UpdateFeedUrl = (settings.UpdateFeedUrl ?? string.Empty).Trim(),
            Language = Localization.IsValidSetting(settings.Language) ? settings.Language : Localization.SystemDefault
        };
        if (normalized.UpdateFeedUrl.Length > 500)
            throw new WorkbenchValidationException("更新源地址不能超过 500 个字符");
        if (normalized.UpdateFeedUrl.Length > 0 && !UpdateService.IsAllowedUrl(normalized.UpdateFeedUrl, out var feedReason))
            throw new WorkbenchValidationException("更新源地址无效：" + feedReason);
        await _store.SetAsync(SettingsKeys.RequestTimeoutSeconds, normalized.RequestTimeoutSeconds.ToString(), ct).ConfigureAwait(false);
        await _store.SetAsync(SettingsKeys.ValidationTimeoutSeconds, normalized.ValidationTimeoutSeconds.ToString(), ct).ConfigureAwait(false);
        await _store.SetAsync(SettingsKeys.MaskStyle, normalized.MaskStyle, ct).ConfigureAwait(false);
        await _store.SetAsync(SettingsKeys.AutoSnapshotBeforeDelete, "true", ct).ConfigureAwait(false);
        await _store.SetAsync(SettingsKeys.UpdateFeedUrl, normalized.UpdateFeedUrl, ct).ConfigureAwait(false);
        await _store.SetAsync(SettingsKeys.Language, normalized.Language, ct).ConfigureAwait(false);
        // 高风险确认是硬性约束，始终为开启状态
        await _store.SetAsync(SettingsKeys.ConfirmHighRisk, "true", ct).ConfigureAwait(false);
    }
}

public class WorkbenchValidationException : Exception
{
    public WorkbenchValidationException(string message) : base(message) { }
}

public sealed class RiskConfirmationDeniedException : Exception
{
    public RiskConfirmationDeniedException(string message) : base(message) { }
}

public sealed class ImportApplyResult
{
    public SnapshotInfo? Snapshot { get; set; }
    public int Imported { get; set; }
    public int Overwritten { get; set; }
    public int Renamed { get; set; }
    public int Skipped { get; set; }
    public List<string> Names { get; set; } = new();
}

/// <summary>服务器领域服务：校验、风险确认、自动快照与审计。</summary>
public sealed class ServerService
{
    private readonly IWorkbenchRepository _repo;
    private readonly IAuditRepository _audit;
    private readonly SnapshotService _snapshots;
    private readonly IRiskConfirmation _confirmation;
    private readonly WorkbenchLog? _log;

    public ServerService(IWorkbenchRepository repo, IAuditRepository audit, SnapshotService snapshots, IRiskConfirmation confirmation, WorkbenchLog? log = null)
    {
        _repo = repo;
        _audit = audit;
        _snapshots = snapshots;
        _confirmation = confirmation;
        _log = log;
    }

    public Task<IReadOnlyList<ServerDefinition>> GetAllAsync(CancellationToken ct = default) => _repo.GetAllServersAsync(ct);

    public Task<ServerDefinition?> GetAsync(string id, CancellationToken ct = default) => _repo.GetServerAsync(id, ct);

    public async Task<ServerDefinition> SaveAsync(ServerDefinition server, CancellationToken ct = default)
    {
        var copy = server.Clone();
        copy.Normalize();
        var risk = RiskEngine.Assess(copy);
        copy.RiskTags = risk.Tags.ToList();
        Validate(copy);

        var all = await _repo.GetAllServersAsync(ct).ConfigureAwait(false);
        var duplicate = all.FirstOrDefault(s => !string.Equals(s.Id, copy.Id, StringComparison.Ordinal) &&
                                                string.Equals(s.Name, copy.Name, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null) throw new WorkbenchValidationException($"服务名称“{copy.Name}”已存在");

        var previous = all.FirstOrDefault(s => string.Equals(s.Id, copy.Id, StringComparison.Ordinal));
        var wasEnabledHigh = previous is not null && previous.Enabled && RiskEngine.Assess(previous).Level == RiskLevel.High;
        var becomesHigh = copy.Enabled && risk.Level == RiskLevel.High && !wasEnabledHigh;
        if (becomesHigh)
        {
            var request = new RiskConfirmationRequest
            {
                Operation = "enable",
                Verb = "启用",
                Target = copy.Name,
                Message = $"服务“{copy.Name}”被判定为高风险，启用后它可以在本机执行命令、访问文件或网络。确认继续？",
                Servers = new[] { copy },
                Assessments = new[] { risk }
            };
            if (!await _confirmation.ConfirmAsync(request, ct).ConfigureAwait(false))
                throw new RiskConfirmationDeniedException("未确认高风险，服务未保存为启用状态");
            await _audit.WriteAsync(new AuditEntry
            {
                Ts = DateTimeOffset.Now,
                ServerId = copy.Id,
                Event = AuditEvents.ServerHighRiskConfirmed,
                Level = "warn",
                DetailJson = JsonSerializer.Serialize(new { name = copy.Name, tags = risk.Tags.Select(t => t.ToKey()).ToArray(), operation = "save" }, JsonDefaults.Compact)
            }, ct).ConfigureAwait(false);
        }

        var now = DateTimeOffset.Now;
        copy.CreatedAt = previous?.CreatedAt ?? now;
        copy.UpdatedAt = now;
        await _repo.UpsertServerAsync(copy, ct).ConfigureAwait(false);

        await _audit.WriteAsync(new AuditEntry
        {
            Ts = now,
            ServerId = copy.Id,
            Event = previous is null ? AuditEvents.ServerCreated : AuditEvents.ServerUpdated,
            Level = "info",
            DetailJson = JsonSerializer.Serialize(new
            {
                name = copy.Name,
                transport = copy.Transport.ToKey(),
                enabled = copy.Enabled,
                riskLevel = risk.Level.ToString(),
                riskTags = risk.Tags.Select(t => t.ToKey()).ToArray(),
                envCount = copy.Env.Count,
                secretCount = copy.Env.Count(e => e.IsSecret),
                toolAllowCount = copy.ToolAllowList.Count,
                toolDenyCount = copy.ToolDenyList.Count
            }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        _log?.Info($"{(previous is null ? "新建" : "更新")}服务“{copy.Name}”（{risk.Level}）");
        return copy;
    }

    private static void Validate(ServerDefinition server)
    {
        if (string.IsNullOrWhiteSpace(server.Name)) throw new WorkbenchValidationException("服务名称不能为空");
        if (server.Name.Length > 80) throw new WorkbenchValidationException("服务名称不能超过 80 个字符");
        if (server.Transport == TransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(server.Command)) throw new WorkbenchValidationException("stdio 服务必须填写启动命令");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(server.Url)) throw new WorkbenchValidationException($"{server.Transport.DisplayName()} 服务必须填写 URL");
            if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new WorkbenchValidationException($"{server.Transport.DisplayName()} 服务的 URL 必须是 http:// 或 https:// 地址");
        }
        foreach (var entry in server.Env.Concat(server.Headers))
        {
            if (string.IsNullOrWhiteSpace(entry.Key)) throw new WorkbenchValidationException("环境变量/请求头的名称不能为空");
            if (entry.Key.Contains('=') || entry.Key.Contains('\0')) throw new WorkbenchValidationException($"名称“{entry.Key}”包含非法字符");
        }
        foreach (var arg in server.Args)
        {
            if (arg.Contains('\0')) throw new WorkbenchValidationException("参数中不能包含空字符");
        }
    }

    public async Task<ServerDefinition> SetEnabledAsync(string serverId, bool enabled, CancellationToken ct = default)
    {
        var server = await _repo.GetServerAsync(serverId, ct).ConfigureAwait(false)
                     ?? throw new WorkbenchValidationException("服务不存在");
        if (server.Enabled == enabled) return server;
        var risk = RiskEngine.Assess(server);
        if (enabled && risk.Level == RiskLevel.High)
        {
            var request = new RiskConfirmationRequest
            {
                Operation = "enable",
                Verb = "启用",
                Target = server.Name,
                Message = $"服务“{server.Name}”被判定为高风险，启用后它可以在本机执行命令、访问文件或网络。确认启用？",
                Servers = new[] { server },
                Assessments = new[] { risk }
            };
            if (!await _confirmation.ConfirmAsync(request, ct).ConfigureAwait(false))
                throw new RiskConfirmationDeniedException("未确认高风险，服务保持停用");
            await _audit.WriteAsync(new AuditEntry
            {
                Ts = DateTimeOffset.Now,
                ServerId = server.Id,
                Event = AuditEvents.ServerHighRiskConfirmed,
                Level = "warn",
                DetailJson = JsonSerializer.Serialize(new { name = server.Name, tags = risk.Tags.Select(t => t.ToKey()).ToArray(), operation = "enable" }, JsonDefaults.Compact)
            }, ct).ConfigureAwait(false);
        }

        await _repo.SetServerEnabledAsync(serverId, enabled, ct).ConfigureAwait(false);
        await _audit.WriteAsync(new AuditEntry
        {
            Ts = DateTimeOffset.Now,
            ServerId = server.Id,
            Event = enabled ? AuditEvents.ServerEnabled : AuditEvents.ServerDisabled,
            Level = "info",
            DetailJson = JsonSerializer.Serialize(new { name = server.Name, enabled, riskLevel = risk.Level.ToString() }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        server.Enabled = enabled;
        server.UpdatedAt = DateTimeOffset.Now;
        _log?.Info($"{(enabled ? "启用" : "停用")}服务“{server.Name}”");
        return server;
    }

    public async Task<SnapshotInfo?> DeleteAsync(string serverId, CancellationToken ct = default)
    {
        var server = await _repo.GetServerAsync(serverId, ct).ConfigureAwait(false)
                     ?? throw new WorkbenchValidationException("服务不存在");
        var snapshot = await _snapshots.CreateAsync($"删除前自动快照：{server.Name}", ct).ConfigureAwait(false);
        await _repo.DeleteServerAsync(serverId, ct).ConfigureAwait(false);
        await _audit.WriteAsync(new AuditEntry
        {
            Ts = DateTimeOffset.Now,
            ServerId = server.Id,
            Event = AuditEvents.ServerDeleted,
            Level = "warn",
            DetailJson = JsonSerializer.Serialize(new { name = server.Name, snapshotId = snapshot.Id }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        _log?.Info($"删除服务“{server.Name}”，快照 #{snapshot.Id}");
        return snapshot;
    }

    public async Task<SnapshotInfo?> DeleteManyAsync(IReadOnlyCollection<string> serverIds, CancellationToken ct = default)
    {
        if (serverIds.Count == 0) return null;
        var all = await _repo.GetAllServersAsync(ct).ConfigureAwait(false);
        var targets = all.Where(s => serverIds.Contains(s.Id)).ToList();
        if (targets.Count == 0) return null;
        var snapshot = await _snapshots.CreateAsync($"批量删除前自动快照（{targets.Count} 个服务）", ct).ConfigureAwait(false);
        await _repo.DeleteServersAsync(targets.Select(s => s.Id).ToList(), ct).ConfigureAwait(false);
        foreach (var server in targets)
        {
            await _audit.WriteAsync(new AuditEntry
            {
                Ts = DateTimeOffset.Now,
                ServerId = server.Id,
                Event = AuditEvents.ServerDeleted,
                Level = "warn",
                DetailJson = JsonSerializer.Serialize(new { name = server.Name, batch = true, snapshotId = snapshot.Id }, JsonDefaults.Compact)
            }, ct).ConfigureAwait(false);
        }
        _log?.Info($"批量删除 {targets.Count} 个服务，快照 #{snapshot.Id}");
        return snapshot;
    }
}

public sealed class ImportService
{
    private readonly IWorkbenchRepository _repo;
    private readonly SnapshotService _snapshots;
    private readonly IAuditRepository _audit;
    private readonly WorkbenchLog? _log;

    public ImportService(IWorkbenchRepository repo, SnapshotService snapshots, IAuditRepository audit, WorkbenchLog? log = null)
    {
        _repo = repo;
        _snapshots = snapshots;
        _audit = audit;
        _log = log;
    }

    public async Task<List<ImportPlanItem>> BuildPlanAsync(IEnumerable<DraftServer> drafts, CancellationToken ct = default)
    {
        var existing = await _repo.GetAllServersAsync(ct).ConfigureAwait(false);
        return ImportPlanner.BuildPlan(drafts, existing);
    }

    public async Task<ImportApplyResult> ApplyAsync(IReadOnlyList<ImportPlanItem> plan, CancellationToken ct = default)
    {
        var existing = (await _repo.GetAllServersAsync(ct).ConfigureAwait(false)).ToList();
        var now = DateTimeOffset.Now;
        var resolved = ImportPlanner.ResolveServers(plan, existing, now);
        var skipped = plan.Count(p => p.Action == ConflictAction.Skip);
        var result = new ImportApplyResult
        {
            Skipped = skipped,
            Imported = resolved.Count,
            Overwritten = plan.Count(p => p.Action == ConflictAction.Overwrite && p.ExistingServerId is not null && resolved.Any(r => r.Id == p.ExistingServerId)),
            Renamed = plan.Count(p => p.Action == ConflictAction.Rename && resolved.Any(r => r.Name == p.FinalName)),
            Names = resolved.Select(r => r.Name).ToList()
        };
        if (resolved.Count == 0)
        {
            _log?.Info("导入已跳过：没有需要写入的服务");
            return result;
        }

        // 导入前自动快照
        result.Snapshot = await _snapshots.CreateAsync("导入前自动快照", ct).ConfigureAwait(false);
        await _repo.UpsertServersAsync(resolved, ct).ConfigureAwait(false);
        await _audit.WriteAsync(new AuditEntry
        {
            Ts = DateTimeOffset.Now,
            Event = AuditEvents.ImportApplied,
            Level = "info",
            DetailJson = JsonSerializer.Serialize(new
            {
                imported = resolved.Count,
                overwritten = result.Overwritten,
                renamed = result.Renamed,
                skipped,
                names = result.Names,
                snapshotId = result.Snapshot?.Id
            }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        _log?.Info($"导入完成：写入 {resolved.Count} 个服务（覆盖 {result.Overwritten}，改名 {result.Renamed}，跳过 {skipped}），快照 #{result.Snapshot?.Id}");
        return result;
    }
}

public sealed class ValidationService
{
    public const int DefaultConcurrency = 4;
    private readonly IWorkbenchRepository _repo;
    private readonly IValidationProbe _probe;
    private readonly IAuditRepository _audit;
    private readonly WorkbenchLog? _log;

    public ValidationService(IWorkbenchRepository repo, IValidationProbe probe, IAuditRepository audit, WorkbenchLog? log = null)
    {
        _repo = repo;
        _probe = probe;
        _audit = audit;
        _log = log;
    }

    public async Task<ValidationOutcome> RunAsync(
        int timeoutSeconds = 10,
        int concurrency = DefaultConcurrency,
        IProgress<ValidationItem>? progress = null,
        CancellationToken ct = default)
    {
        var all = await _repo.GetAllServersAsync(ct).ConfigureAwait(false);
        var servers = all.Where(s => s.Enabled).ToList();
        var started = DateTimeOffset.Now;
        var sw = Stopwatch.StartNew();
        var items = new ValidationItem[servers.Count];
        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var tasks = servers.Select(async (server, index) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var serverClock = Stopwatch.StartNew();
                ProbeResult probeResult;
                try
                {
                    probeResult = await _probe.ProbeAsync(server, TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    probeResult = new ProbeResult
                    {
                        Status = ValidationStatus.HandshakeFailed,
                        LatencyMs = serverClock.ElapsedMilliseconds,
                        Error = ex.Message
                    };
                }
                var item = new ValidationItem
                {
                    ServerId = server.Id,
                    ServerName = server.Name,
                    Status = probeResult.Status,
                    LatencyMs = probeResult.LatencyMs > 0 ? probeResult.LatencyMs : serverClock.ElapsedMilliseconds,
                    ToolCount = probeResult.ToolCount,
                    StderrExcerpt = Truncate(probeResult.StderrExcerpt, 600),
                    Error = Truncate(probeResult.Error, 300),
                    CompletedAt = DateTimeOffset.Now
                };
                items[index] = item;
                progress?.Report(item);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        sw.Stop();
        var finished = DateTimeOffset.Now;
        var list = items.Where(i => i is not null).ToList();
        var run = new ValidationRun
        {
            StartedAt = started,
            FinishedAt = finished,
            Total = servers.Count,
            OkCount = list.Count(i => i.Status == ValidationStatus.Ok),
            FailedCount = list.Count(i => i.Status != ValidationStatus.Ok),
            DurationMs = sw.ElapsedMilliseconds
        };
        var runId = await _repo.SaveValidationRunAsync(run, list, ct).ConfigureAwait(false);
        run.Id = runId;
        foreach (var item in list) item.RunId = runId;
        await _audit.WriteAsync(new AuditEntry
        {
            Ts = DateTimeOffset.Now,
            Event = AuditEvents.ValidationCompleted,
            Level = run.FailedCount > 0 ? "warn" : "info",
            DetailJson = JsonSerializer.Serialize(new
            {
                runId,
                total = run.Total,
                ok = run.OkCount,
                failed = run.FailedCount,
                durationMs = run.DurationMs,
                statuses = list.GroupBy(i => i.Status.ToKey()).ToDictionary(g => g.Key, g => g.Count())
            }, JsonDefaults.Compact)
        }, ct).ConfigureAwait(false);
        _log?.Info($"批量校验完成：{run.OkCount}/{run.Total} 正常，耗时 {run.DurationMs} ms");
        return new ValidationOutcome { Run = run, Items = list };
    }

    public Task<IReadOnlyList<ValidationRun>> GetRunsAsync(int limit = 30, CancellationToken ct = default) => _repo.GetValidationRunsAsync(limit, ct);

    public Task<IReadOnlyList<ValidationItem>> GetLatestItemsAsync(CancellationToken ct = default) => _repo.GetLatestValidationItemsAsync(ct);

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }
}
