using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace McpWorkbench.Core;

/// <summary>DPAPI / 测试替身使用的机密保护接口。密文以 Base64 文本保存。</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly JsonSerializerOptions Indented = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>落库形态的条目：Value 为密文。</summary>
public sealed class EncryptedEntry
{
    [JsonPropertyName("key")] public string Key { get; set; } = string.Empty;
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    [JsonPropertyName("is_secret")] public bool IsSecret { get; set; }
}

public static class ConfigCodec
{
    public static List<EncryptedEntry> Encrypt(IEnumerable<ConfigEntry> entries, ISecretProtector protector) =>
        entries.Select(e => new EncryptedEntry
        {
            Key = e.Key,
            Value = protector.Protect(e.Value ?? string.Empty),
            IsSecret = e.IsSecret
        }).ToList();

    public static List<ConfigEntry> Decrypt(IEnumerable<EncryptedEntry> entries, ISecretProtector protector) =>
        entries.Select(e => new ConfigEntry(e.Key, UnprotectOrEmpty(protector, e.Value), e.IsSecret)).ToList();

    public static string EncryptToJson(IEnumerable<ConfigEntry> entries, ISecretProtector protector) =>
        JsonSerializer.Serialize(Encrypt(entries, protector), JsonDefaults.Compact);

    public static List<ConfigEntry> DecryptFromJson(string? json, ISecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<ConfigEntry>();
        try
        {
            var stored = JsonSerializer.Deserialize<List<EncryptedEntry>>(json, JsonDefaults.Compact) ?? new List<EncryptedEntry>();
            return Decrypt(stored, protector);
        }
        catch (JsonException)
        {
            return new List<ConfigEntry>();
        }
    }

    public static List<EncryptedEntry> ParseEncryptedJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<EncryptedEntry>();
        try
        {
            return JsonSerializer.Deserialize<List<EncryptedEntry>>(json, JsonDefaults.Compact) ?? new List<EncryptedEntry>();
        }
        catch (JsonException)
        {
            return new List<EncryptedEntry>();
        }
    }

    private static string UnprotectOrEmpty(ISecretProtector protector, string cipher)
    {
        try
        {
            return protector.Unprotect(cipher);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return string.Empty;
        }
    }
}

public static class SecretHeuristics
{
    private static readonly Regex KeyPattern = new(
        @"(^|_)(API_?KEY|KEY|TOKEN|SECRET|PASSWORD|PASSWD|PASS|CREDENTIALS?|AUTH|AUTHORIZATION|COOKIE|PRIVATE_?KEY|ACCESS_?KEY|CLIENT_?SECRET|CONNECTION_?STRING)($|_)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsSecretKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var normalized = Regex.Replace(key.Trim(), @"[^A-Za-z0-9]+", "_");
        if (KeyPattern.IsMatch(normalized)) return true;
        var upper = normalized.ToUpperInvariant();
        return upper.Contains("TOKEN") || upper.Contains("SECRET") || upper.Contains("PASSWORD") ||
               upper.Contains("PASSWD") || upper.Contains("APIKEY") || upper.Contains("API_KEY") ||
               upper.Contains("CREDENTIAL") || upper.Contains("PRIVATE_KEY") || upper.Contains("ACCESS_KEY");
    }
}

public static class Masking
{
    public const string Dots = "••••";

    public static string DotsAndTail(string? secret, int tail = 4)
    {
        var value = secret ?? string.Empty;
        if (value.Length == 0) return "（未设置）";
        if (value.Length <= tail) return Dots;
        return Dots + value[^tail..];
    }

    public static string TailOnly(string? secret, int tail = 4)
    {
        var value = secret ?? string.Empty;
        if (value.Length == 0) return "（未设置）";
        if (value.Length <= tail) return Dots;
        return value[^tail..];
    }

    /// <summary>style: "tail_only" 时只露末 4 位；其余均为 "••••" + 末 4 位。</summary>
    public static string Format(string? secret, string? style)
    {
        return string.Equals(style, "tail_only", StringComparison.OrdinalIgnoreCase)
            ? TailOnly(secret)
            : DotsAndTail(secret);
    }

    public static string Tail(string? secret, int tail = 4)
    {
        var value = secret ?? string.Empty;
        return value.Length == 0 ? string.Empty : value[^Math.Min(tail, value.Length)..];
    }
}

/// <summary>把已知机密明文从任意日志文本中抹除，输出到日志/审计前统一经过它。</summary>
public static class Redaction
{
    public static string Scrub(string? text, IEnumerable<string?>? secrets)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var list = secrets?
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length)
            .ToList();
        if (list is null || list.Count == 0) return text;
        var result = text;
        foreach (var secret in list)
        {
            result = result.Replace(secret, Masking.Dots, StringComparison.Ordinal);
        }
        return result;
    }

    public static IEnumerable<string> SecretsOf(ServerDefinition server) =>
        server.Env.Concat(server.Headers).Where(e => e.IsSecret && !string.IsNullOrEmpty(e.Value)).Select(e => e.Value);
}

/// <summary>风险打标与定级。权重：local_command=1，file_access=2，network_access=1，secret_env=1（随请求头外发再加 1）；合计 &gt;=3 判为高。</summary>
public static class RiskEngine
{
    private static readonly Regex UrlPattern = new(@"\b(?:https?|socks5?|wss?)://", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HostPortPattern = new(@"\b(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1\]):\d+\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PathPattern = new(@"(^|[=\s""'])([A-Za-z]:[\\/]|\\\\[^\\\s]|~[\\/]|\.{1,2}[\\/]|/[\w.~-]+)", RegexOptions.Compiled);
    private static readonly Regex NetworkKeyPattern = new(@"(^|_)(URL|URI|ENDPOINT|PROXY|BASE_?URL|API_?BASE|SERVER_?URL|HOST|PORT|SERVER)($|_)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static RiskAssessment Assess(ServerDefinition server) =>
        Assess(server.Transport, server.Command, server.Args, server.Cwd, server.Url,
            server.Env.Select(e => (e.Key, e.Value, e.IsSecret)),
            server.Headers.Select(e => (e.Key, e.Value, e.IsSecret)));

    public static RiskAssessment Assess(
        TransportKind transport,
        string? command,
        IEnumerable<string>? args,
        string? cwd,
        string? url,
        IEnumerable<(string Key, string Value, bool IsSecret)>? env,
        IEnumerable<(string Key, string Value, bool IsSecret)>? headers = null)
    {
        var tags = new List<RiskTag>();
        var reasons = new List<string>();
        var envList = (env ?? Enumerable.Empty<(string Key, string Value, bool IsSecret)>()).ToList();
        var headerList = (headers ?? Enumerable.Empty<(string Key, string Value, bool IsSecret)>()).ToList();
        var argList = (args ?? Enumerable.Empty<string>()).Where(a => !string.IsNullOrEmpty(a)).ToList();

        if (transport == TransportKind.Stdio)
        {
            tags.Add(RiskTag.LocalCommand);
            reasons.Add("stdio 传输会在本机启动子进程");
        }

        var pathHit = false;
        if (transport == TransportKind.Stdio)
        {
            if (!string.IsNullOrWhiteSpace(cwd) || PathPattern.IsMatch(command ?? string.Empty) || argList.Any(a => PathPattern.IsMatch(a)))
            {
                pathHit = true;
            }
        }
        if (pathHit)
        {
            tags.Add(RiskTag.FileAccess);
            reasons.Add("命令、参数或工作目录包含文件路径");
        }

        var networkHit = transport != TransportKind.Stdio;
        var networkReason = transport switch
        {
            TransportKind.Sse => "SSE 传输会连接远程端点",
            TransportKind.StreamableHttp => "Streamable HTTP 传输会连接远程端点",
            _ => null
        };
        if (!networkHit)
        {
            if (UrlPattern.IsMatch(command ?? string.Empty) || argList.Any(a => UrlPattern.IsMatch(a)))
            {
                networkHit = true;
                networkReason = "命令或参数包含网络地址";
            }
            else
            {
                var envHit = envList.FirstOrDefault(e =>
                    NetworkKeyPattern.IsMatch((e.Key ?? string.Empty).Replace('-', '_')) ||
                    UrlPattern.IsMatch(e.Value ?? string.Empty) ||
                    HostPortPattern.IsMatch(e.Value ?? string.Empty));
                if (!string.IsNullOrEmpty(envHit.Key))
                {
                    networkHit = true;
                    networkReason = $"环境变量 {envHit.Key} 暴露网络配置或地址";
                }
            }
        }
        if (networkHit)
        {
            tags.Add(RiskTag.NetworkAccess);
            reasons.Add(networkReason ?? "存在网络访问配置");
        }

        var secretEntries = envList.Concat(headerList).Where(e => e.IsSecret && !string.IsNullOrWhiteSpace(e.Key)).ToList();
        var secretHeaderCount = headerList.Count(e => e.IsSecret && !string.IsNullOrWhiteSpace(e.Key));
        if (secretEntries.Count > 0)
        {
            tags.Add(RiskTag.SecretEnv);
            var names = string.Join("、", secretEntries.Select(e => e.Key).Distinct().Take(4));
            reasons.Add($"包含机密条目（{names}），界面与日志均会掩码");
        }

        // 权重：local=1、file=2、network=1、secret=1；随请求头外发的机密额外加 1 分（凭据明文发往远端）
        var score = tags.Sum(Weight) + (secretHeaderCount > 0 ? 1 : 0);
        var level = score <= 1 ? RiskLevel.Low : score == 2 ? RiskLevel.Medium : RiskLevel.High;
        return new RiskAssessment(tags, level, score, reasons);
    }

    private static int Weight(RiskTag tag) => tag switch
    {
        RiskTag.LocalCommand => 1,
        RiskTag.FileAccess => 2,
        RiskTag.NetworkAccess => 1,
        RiskTag.SecretEnv => 1,
        _ => 0
    };

    public static string DisplayName(RiskLevel level) => level switch
    {
        RiskLevel.High => "高风险",
        RiskLevel.Medium => "中风险",
        _ => "低风险"
    };
}
