using System.Text.Json.Nodes;
using McpWorkbench.Core;
using McpWorkbench.Runtime;

namespace McpWorkbench.Tests;

public class ValidationTests
{
    private sealed class ConcurrencyProbe : IValidationProbe
    {
        private int _current;
        private int _max;
        public int MaxObserved => Volatile.Read(ref _max);
        public int Calls => _calls;
        private int _calls;

        public async Task<ProbeResult> ProbeAsync(ServerDefinition server, TimeSpan timeout, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _current);
            int snapshot;
            do
            {
                snapshot = Volatile.Read(ref _max);
                if (now <= snapshot) break;
            } while (Interlocked.CompareExchange(ref _max, now, snapshot) != snapshot);
            try
            {
                await Task.Delay(80, ct);
                await Task.Delay(40, ct);
                return new ProbeResult { Status = ValidationStatus.Ok, LatencyMs = server.Args.Count, ToolCount = server.Args.Count };
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }

    [Fact]
    public async Task Batch_validation_runs_with_four_way_concurrency_and_persists_results()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var probe = new ConcurrencyProbe();
        var service = new ValidationService(ws.Repo, probe, ws.AuditRepo);
        for (var i = 0; i < 20; i++)
        {
            var server = TestServers.LowRiskStdio($"s{i:00}", "node", "x.js");
            server.Args.Add(i.ToString());
            await ws.Repo.UpsertServerAsync(server);
        }
        // 停用的服务不参与校验
        var disabled = TestServers.LowRiskStdio("disabled", "node", "d.js");
        disabled.Enabled = false;
        await ws.Repo.UpsertServerAsync(disabled);

        var seen = new List<ValidationItem>();
        var progress = new Progress<ValidationItem>(item => { lock (seen) seen.Add(item); });
        var outcome = await service.RunAsync(timeoutSeconds: 10, concurrency: 4, progress: progress);
        Assert.Equal(20, outcome.Run.Total);
        Assert.Equal(20, outcome.Run.OkCount);
        Assert.Equal(0, outcome.Run.FailedCount);
        Assert.Equal(4, probe.MaxObserved);
        Assert.Equal(20, probe.Calls);
        Assert.True(outcome.Run.Id > 0);
        Assert.True(outcome.Run.DurationMs < 60_000);
        Assert.All(outcome.Items, i => Assert.Equal(ValidationStatus.Ok, i.Status));
        var latest = await ws.Repo.GetLatestValidationItemsAsync();
        Assert.Equal(20, latest.Count);
        var runs = await ws.Repo.GetValidationRunsAsync();
        Assert.Single(runs);
        Assert.Contains(await ws.AuditRepo.QueryAsync(), a => a.Event == AuditEvents.ValidationCompleted);
    }

    [Fact]
    public async Task Batch_validation_of_twenty_real_mock_servers_finishes_under_sixty_seconds()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        for (var i = 0; i < 20; i++)
        {
            var server = TestServers.Mock($"mock{i:00}", "normal");
            server.Command = TestPaths.MockServerExe;
            await ws.Repo.UpsertServerAsync(server);
        }
        // 先预热一个服务：CI 运行器首次启动自包含进程与 JIT 明显更慢，不计入批量校验计时
        var warmup = await ws.Probe.ProbeAsync(TestServers.Mock("warmup", "normal"), TimeSpan.FromSeconds(30));
        Assert.Equal(ValidationStatus.Ok, warmup.Status);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await ws.Validation.RunAsync(timeoutSeconds: 30, concurrency: 4);
        sw.Stop();
        Assert.Equal(20, outcome.Run.Total);
        Assert.Equal(20, outcome.Run.OkCount);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60));
        Assert.All(outcome.Items, i => { Assert.Equal(6, i.ToolCount); Assert.True(i.LatencyMs >= 0); });
        Assert.Equal(20, outcome.LatestByServer.Count);
    }
}
