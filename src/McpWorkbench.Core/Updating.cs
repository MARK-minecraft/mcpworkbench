using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace McpWorkbench.Core;

/// <summary>更新源 updates.json 的清单。所有字段为 camelCase，反序列化忽略大小写。</summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public long Size { get; set; }
}

public sealed class UpdateCheckResult
{
    public bool HasUpdate { get; set; }
    public string CurrentVersion { get; set; } = string.Empty;
    public UpdateManifest? Manifest { get; set; }
    public string? Error { get; set; }
    public bool IsError => !string.IsNullOrEmpty(Error);
}

public sealed class UpdateException : Exception
{
    public UpdateException(string message) : base(message) { }
    public UpdateException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// 轻量自动更新：从 updates.json 清单检查新版本，下载更新包（zip，内含 McpWorkbench.exe 与 mcpwb-bridge.exe），
/// 校验大小与 SHA-256 后解压到暂存目录。仅允许 https（回环地址允许 http 以便本地测试）。
/// 清单与包本身应配合 HTTPS 发布，并对发布产物做代码签名。
/// </summary>
public sealed class UpdateService
{
    private const long MaxManifestBytes = 256 * 1024;
    private const long MaxPackageBytes = 1024L * 1024 * 1024;
    private readonly HttpClient _http;

    public UpdateService(HttpClient? http = null)
    {
        if (http is not null)
        {
            _http = http;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    public static bool IsAllowedUrl(string? url, out string reason)
    {
        reason = string.Empty;
        if (!Uri.TryCreate(url ?? string.Empty, UriKind.Absolute, out var uri))
        {
            reason = "地址不是有效的绝对 URL";
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        if (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) return true;
        reason = "仅允许 https:// 地址（本机回环地址可用 http:// 测试）";
        return false;
    }

    public static Version ParseVersion(string? text, out string normalized)
    {
        var raw = (text ?? string.Empty).Trim();
        if (raw.StartsWith('v') || raw.StartsWith('V')) raw = raw[1..];
        var plus = raw.IndexOf('+');
        if (plus >= 0) raw = raw[..plus];
        var dash = raw.IndexOf('-');
        if (dash >= 0) raw = raw[..dash];
        if (!Version.TryParse(raw, out var parsed))
            throw new FormatException($"无法识别的版本号：{text}");
        var v = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
        normalized = $"{v.Major}.{v.Minor}.{v.Build}";
        return v;
    }

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, string feedUrl, CancellationToken ct = default)
    {
        var current = ParseVersion(currentVersion, out var currentText);
        var result = new UpdateCheckResult { CurrentVersion = currentText };
        if (!IsAllowedUrl(feedUrl, out var reason))
        {
            result.Error = reason;
            return result;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await _http.GetAsync(feedUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                result.Error = $"更新源返回 HTTP {(int)response.StatusCode}";
                return result;
            }
            var bytes = await ReadLimitedAsync(response, MaxManifestBytes, timeout.Token).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(bytes, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            if (manifest is null) { result.Error = "更新清单为空"; return result; }
            if (string.IsNullOrWhiteSpace(manifest.Version)) { result.Error = "更新清单缺少 version"; return result; }
            if (!IsAllowedUrl(manifest.Url, out var urlReason)) { result.Error = "更新包地址无效：" + urlReason; return result; }
            if (!IsSha256Hex(manifest.Sha256)) { result.Error = "更新清单的 sha256 不是 64 位十六进制字符串"; return result; }

            var candidate = ParseVersion(manifest.Version, out _);
            result.Manifest = manifest;
            result.HasUpdate = candidate > current;
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Error = "检查更新超时";
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException or JsonException)
        {
            result.Error = "检查更新失败：" + ex.Message;
            return result;
        }
    }

    /// <summary>下载更新包、校验大小与 SHA-256、解压到暂存目录并返回 payload 目录。</summary>
    public async Task<string> DownloadAndStageAsync(UpdateManifest manifest, string stagingRoot, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (manifest is null) throw new ArgumentNullException(nameof(manifest));
        if (!IsAllowedUrl(manifest.Url, out var reason)) throw new UpdateException("更新包地址无效：" + reason);
        if (!IsSha256Hex(manifest.Sha256)) throw new UpdateException("更新包的 sha256 无效");
        if (manifest.Size > MaxPackageBytes) throw new UpdateException("更新包大小超出允许范围");

        try
        {
            var stageDir = Path.Combine(stagingRoot, "stage-" + Guid.NewGuid().ToString("N")[..8]);
            var payloadDir = Path.Combine(stageDir, "payload");
            var packagePath = Path.Combine(stageDir, "package.zip");
            Directory.CreateDirectory(stageDir);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            using var response = await _http.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new UpdateException($"下载更新包失败：HTTP {(int)response.StatusCode}");

            var total = manifest.Size > 0 ? manifest.Size : (response.Content.Headers.ContentLength ?? 0);
            long received = 0;
            string actualHash;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            using (var target = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var n = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    received += n;
                    if (received > MaxPackageBytes) throw new UpdateException("更新包超过 1 GB，已中止");
                    sha.AppendData(buffer, 0, n);
                    await target.WriteAsync(buffer.AsMemory(0, n), timeout.Token).ConfigureAwait(false);
                    if (total > 0) progress?.Report(Math.Min(1.0, received / (double)total));
                }
                await target.FlushAsync(timeout.Token).ConfigureAwait(false);
                actualHash = Convert.ToHexString(sha.GetHashAndReset());
            }

            if (manifest.Size > 0 && received != manifest.Size)
                throw new UpdateException($"更新包大小不符：期望 {manifest.Size} 字节，实际 {received} 字节");
            if (!string.Equals(actualHash, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("更新包 SHA-256 校验失败，已拒绝安装");

            Directory.CreateDirectory(payloadDir);
            ZipFile.ExtractToDirectory(packagePath, payloadDir, overwriteFiles: true);
            var appExe = Path.Combine(payloadDir, "McpWorkbench.exe");
            if (!File.Exists(appExe))
                throw new UpdateException("更新包缺少 McpWorkbench.exe");
            if (!File.Exists(Path.Combine(payloadDir, "mcpwb-bridge.exe")))
                throw new UpdateException("更新包缺少 mcpwb-bridge.exe");
            try { File.Delete(packagePath); } catch { /* 不影响安装 */ }
            progress?.Report(1.0);
            return payloadDir;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException("下载更新包超时");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            throw new UpdateException("下载或解压更新包失败：" + ex.Message, ex);
        }
    }

    private static bool IsSha256Hex(string? sha)
    {
        var s = (sha ?? string.Empty).Trim();
        if (s.Length != 64) return false;
        foreach (var ch in s)
            if (!Uri.IsHexDigit(ch)) return false;
        return true;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, long limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long length && length > limit)
            throw new UpdateException("更新清单文件过大");
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (memory.Length + n > limit) throw new UpdateException("更新清单文件过大");
            memory.Write(buffer, 0, n);
        }
        return memory.ToArray();
    }
}

/// <summary>把暂存目录里的新版本文件替换到安装目录并重启应用（供 --apply-update 模式使用）。</summary>
public static class UpdateInstaller
{
    public static readonly string[] PayloadFiles = { "McpWorkbench.exe", "mcpwb-bridge.exe" };

    /// <summary>
    /// 等待旧进程退出 → 逐个文件写入 .new 后原子替换 → 可选重启安装目录中的应用。
    /// waitPid 不存在或已退出时立即继续；restart=false 仅替换文件（便于测试）。
    /// </summary>
    public static int Apply(string payloadDir, string installDir, int waitPid, Action<string>? log = null, bool restart = true)
    {
        try
        {
            payloadDir = Path.GetFullPath(payloadDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            installDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(payloadDir, installDir, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("暂存目录与安装目录相同，拒绝更新");
            if (!Directory.Exists(payloadDir)) throw new UpdateException("暂存目录不存在：" + payloadDir);
            if (!Directory.Exists(installDir)) Directory.CreateDirectory(installDir);

            WaitForExit(waitPid, TimeSpan.FromSeconds(30));

            foreach (var name in PayloadFiles)
            {
                var source = Path.Combine(payloadDir, name);
                if (!File.Exists(source)) throw new UpdateException("更新包缺少 " + name);
                var destination = Path.Combine(installDir, name);
                ReplaceWithRetry(source, destination);
                log?.Invoke("已更新 " + name);
            }

            if (restart)
            {
                var exe = Path.Combine(installDir, "McpWorkbench.exe");
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = installDir,
                    UseShellExecute = false
                })?.Dispose();
                log?.Invoke("已启动新版本");
            }
            return 0;
        }
        catch (Exception ex)
        {
            log?.Invoke("更新失败：" + ex.Message);
            return 1;
        }
    }

    private static void WaitForExit(int pid, TimeSpan timeout)
    {
        if (pid <= 0) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                throw new UpdateException("旧进程未在限定时间内退出");
        }
        catch (ArgumentException)
        {
            // 进程已退出
        }
        catch (InvalidOperationException)
        {
            // 进程已退出
        }
    }

    private static void ReplaceWithRetry(string source, string destination)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            try
            {
                var temp = destination + ".new";
                File.Copy(source, temp, overwrite: true);
                File.Move(temp, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                Thread.Sleep(300);
            }
        }
        throw new UpdateException("替换文件失败（可能仍被占用）：" + destination, last!);
    }
}
