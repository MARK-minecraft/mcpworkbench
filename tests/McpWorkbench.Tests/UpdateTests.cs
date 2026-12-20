using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using McpWorkbench.Core;

namespace McpWorkbench.Tests;

public class UpdateTests
{
    [Fact]
    public async Task Update_check_compares_versions_and_reports_errors()
    {
        var zip = TestPackage.BuildZip(("McpWorkbench.exe", "new-app"), ("mcpwb-bridge.exe", "new-bridge"));
        var sha = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        await using var server = new LoopbackFileServer();
        var zipUrl = server.AddFile("/downloads/McpWorkbench-1.2.0.zip", "application/zip", zip);
        server.AddText("/updates.json", "application/json", $$"""
        {
          "version": "1.2.0",
          "notes": "修复若干问题\n新增功能",
          "publishedAt": "2026-12-20T12:00:00+08:00",
          "url": "{{zipUrl}}",
          "sha256": "{{sha}}",
          "size": {{zip.Length}}
        }
        """);

        var service = new UpdateService();
        var feed = server.Url + "/updates.json";
        var found = await service.CheckAsync("1.0.0", feed);
        Assert.False(found.IsError);
        Assert.True(found.HasUpdate);
        Assert.Equal("1.2.0", found.Manifest!.Version);
        Assert.Contains("新增功能", found.Manifest.Notes);

        var latest = await service.CheckAsync("1.2.0", feed);
        Assert.False(latest.HasUpdate);
        Assert.False(latest.IsError);

        var newer = await service.CheckAsync("1.10.0", feed);
        Assert.False(newer.HasUpdate);

        var insecure = await service.CheckAsync("1.0.0", "http://example.test/updates.json");
        Assert.True(insecure.IsError);
        Assert.Contains("https", insecure.Error!, StringComparison.OrdinalIgnoreCase);

        server.AddText("/bad.json", "application/json", "{not json");
        var bad = await service.CheckAsync("1.0.0", server.Url + "/bad.json");
        Assert.True(bad.IsError);

        var missing = await service.CheckAsync("1.0.0", server.Url + "/nope.json");
        Assert.True(missing.IsError);
        Assert.Contains("404", missing.Error);
    }

    [Fact]
    public async Task Update_download_verifies_hash_and_stages_payload()
    {
        var zip = TestPackage.BuildZip(("McpWorkbench.exe", "new-app-binary"), ("mcpwb-bridge.exe", "new-bridge-binary"));
        var sha = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        await using var server = new LoopbackFileServer();
        var zipUrl = server.AddFile("/pkg.zip", "application/zip", zip);
        var manifest = new UpdateManifest { Version = "1.3.0", Url = zipUrl, Sha256 = sha, Size = zip.Length };

        var staging = Path.Combine(Path.GetTempPath(), "mcpwb-update-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var service = new UpdateService();
            double? lastProgress = null;
            var payload = await service.DownloadAndStageAsync(manifest, staging, new SyncProgress(p => lastProgress = p));
            Assert.Equal("new-app-binary", File.ReadAllText(Path.Combine(payload, "McpWorkbench.exe")));
            Assert.Equal("new-bridge-binary", File.ReadAllText(Path.Combine(payload, "mcpwb-bridge.exe")));
            Assert.Equal(1.0, lastProgress);

            var tampered = new UpdateManifest { Version = "1.3.0", Url = zipUrl, Sha256 = new string('0', 64), Size = zip.Length };
            var ex = await Assert.ThrowsAsync<UpdateException>(() => service.DownloadAndStageAsync(tampered, staging));
            Assert.Contains("SHA-256", ex.Message);

            var wrongSize = new UpdateManifest { Version = "1.3.0", Url = zipUrl, Sha256 = sha, Size = zip.Length + 1 };
            var sizeEx = await Assert.ThrowsAsync<UpdateException>(() => service.DownloadAndStageAsync(wrongSize, staging));
            Assert.Contains("大小不符", sizeEx.Message);

            var incompleteZip = TestPackage.BuildZip(("McpWorkbench.exe", "only-app"));
            var incompleteUrl = server.AddFile("/incomplete.zip", "application/zip", incompleteZip);
            var incomplete = new UpdateManifest
            {
                Version = "1.3.0",
                Url = incompleteUrl,
                Sha256 = Convert.ToHexString(SHA256.HashData(incompleteZip)).ToLowerInvariant(),
                Size = incompleteZip.Length
            };
            var missingEx = await Assert.ThrowsAsync<UpdateException>(() => service.DownloadAndStageAsync(incomplete, staging));
            Assert.Contains("mcpwb-bridge.exe", missingEx.Message);

            var insecure = new UpdateManifest { Version = "1.3.0", Url = "http://example.test/pkg.zip", Sha256 = sha };
            await Assert.ThrowsAsync<UpdateException>(() => service.DownloadAndStageAsync(insecure, staging));
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public void Update_installer_replaces_files_without_restart()
    {
        using var temp = new TempDirectory("mcpwb-installer");
        var payload = Path.Combine(temp.Path, "payload");
        var install = Path.Combine(temp.Path, "install");
        Directory.CreateDirectory(payload);
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(payload, "McpWorkbench.exe"), "v2-app");
        File.WriteAllText(Path.Combine(payload, "mcpwb-bridge.exe"), "v2-bridge");
        File.WriteAllText(Path.Combine(install, "McpWorkbench.exe"), "v1-app");
        File.WriteAllText(Path.Combine(install, "mcpwb-bridge.exe"), "v1-bridge");
        File.WriteAllText(Path.Combine(install, "unrelated.txt"), "keep-me");

        var logs = new List<string>();
        var exit = UpdateInstaller.Apply(payload, install, waitPid: 0, log: logs.Add, restart: false);
        Assert.Equal(0, exit);
        Assert.Equal("v2-app", File.ReadAllText(Path.Combine(install, "McpWorkbench.exe")));
        Assert.Equal("v2-bridge", File.ReadAllText(Path.Combine(install, "mcpwb-bridge.exe")));
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(install, "unrelated.txt")));
        Assert.False(File.Exists(Path.Combine(install, "McpWorkbench.exe.new")));
        Assert.Contains(logs, l => l.Contains("已更新 McpWorkbench.exe"));

        var same = UpdateInstaller.Apply(payload, payload, waitPid: 0, log: logs.Add, restart: false);
        Assert.Equal(1, same);

        File.Delete(Path.Combine(payload, "mcpwb-bridge.exe"));
        var missing = UpdateInstaller.Apply(payload, install, waitPid: 0, log: logs.Add, restart: false);
        Assert.Equal(1, missing);
        Assert.Contains(logs, l => l.Contains("mcpwb-bridge.exe"));
    }

    private sealed class SyncProgress : IProgress<double>
    {
        private readonly Action<double> _onReport;
        public SyncProgress(Action<double> onReport) => _onReport = onReport;
        public void Report(double value) => _onReport(value);
    }

    private static class TestPackage
    {
        public static byte[] BuildZip(params (string Name, string Content)[] entries)
        {
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, content) in entries)
                {
                    var entry = archive.CreateEntry(name);
                    using var stream = entry.Open();
                    var bytes = Encoding.UTF8.GetBytes(content);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }
            return memory.ToArray();
        }
    }
}

/// <summary>测试用回环静态文件服务：按路径返回预置内容，支持 404。</summary>
internal sealed class LoopbackFileServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, (string ContentType, byte[] Body)> _files = new(StringComparer.Ordinal);

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";

    public LoopbackFileServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string AddFile(string path, string contentType, byte[] body)
    {
        _files[path] = (contentType, body);
        return Url + path;
    }

    public string AddText(string path, string contentType, string text) => AddFile(path, contentType, Encoding.UTF8.GetBytes(text));

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read <= 0) return;
                var text = Encoding.ASCII.GetString(buffer, 0, read);
                var firstLine = text.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
                var parts = firstLine.Split(' ');
                var path = parts.Length >= 2 ? parts[1] : string.Empty;
                if (_files.TryGetValue(path, out var file))
                {
                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: {file.ContentType}\r\nContent-Length: {file.Body.Length}\r\nConnection: close\r\n\r\n";
                    var headBytes = Encoding.ASCII.GetBytes(head);
                    await stream.WriteAsync(headBytes, _cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(file.Body, _cts.Token).ConfigureAwait(false);
                }
                else
                {
                    var notFound = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(notFound), _cts.Token).ConfigureAwait(false);
                }
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 测试服务器忽略连接异常
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* 忽略 */ }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { /* 忽略 */ }
        _cts.Dispose();
    }
}
