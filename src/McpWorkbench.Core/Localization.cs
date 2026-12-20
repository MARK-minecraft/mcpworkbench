using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace McpWorkbench.Core;

public sealed record LanguageOption(string Code, string NativeName);

/// <summary>
/// 界面语言与会话内文案翻译。源码文案以简体中文为基准；切换到 English 时通过内置目录
/// （Localization/en-US.json）做精确或模板替换；未命中任何规则的字符串原样返回。
/// 领域层与界面层共用本类，切换语言在应用重启后生效。
/// </summary>
public static class Localization
{
    public const string ChineseSimplified = "zh-CN";
    public const string English = "en-US";
    public const string SystemDefault = "system";

    public static IReadOnlyList<LanguageOption> Options { get; } = new[]
    {
        new LanguageOption(SystemDefault, "跟随系统"),
        new LanguageOption(ChineseSimplified, "简体中文"),
        new LanguageOption(English, "English")
    };

    private static string _current = ChineseSimplified;

    public static string Current => Volatile.Read(ref _current);
    public static bool IsEnglish => string.Equals(Current, English, StringComparison.OrdinalIgnoreCase);

    public static bool IsValidSetting(string? code) =>
        code is SystemDefault or ChineseSimplified or English;

    public static string EffectiveLanguage(string? setting)
    {
        var code = (setting ?? SystemDefault).Trim();
        if (code == English) return English;
        if (code == ChineseSimplified) return ChineseSimplified;
        var ui = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return string.Equals(ui, "zh", StringComparison.OrdinalIgnoreCase) ? ChineseSimplified : English;
    }

    /// <summary>按设置值（system / zh-CN / en-US）设置当前语言并立即返回生效代码。</summary>
    public static string SetLanguage(string? setting)
    {
        var effective = EffectiveLanguage(setting);
        Volatile.Write(ref _current, effective);
        return effective;
    }

    public static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
            if (ch >= '\u4e00' && ch <= '\u9fff') return true;
        return false;
    }

    /// <summary>把基准中文文案翻译为当前语言；中文模式或未命中译文时原样返回。</summary>
    public static string Translate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        if (!IsEnglish) return text;
        if (!ContainsCjk(text)) return text;
        return EnglishCatalog.Translate(text);
    }
}

/// <summary>英文翻译目录：从嵌入资源 Localization/en-US.json 载入 exact（精确）与 templates（模板，{0} 占位）。</summary>
internal static class EnglishCatalog
{
    private sealed record TemplateRule(Regex Pattern, string Translation, int[] GroupForPlaceholder);

    private static readonly Dictionary<string, string> Exact = new(StringComparer.Ordinal);
    private static readonly Dictionary<char, List<TemplateRule>> ByFirstChar = new();
    private static readonly List<TemplateRule> AnyStart = new();

    static EnglishCatalog()
    {
        try
        {
            var asm = typeof(EnglishCatalog).Assembly;
            var name = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("Localization.en-US.json", StringComparison.OrdinalIgnoreCase));
            if (name is null) return;
            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) return;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.TryGetProperty("exact", out var exact) && exact.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in exact.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String)
                        Exact[Normalize(p.Name)] = p.Value.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("templates", out var templates) && templates.ValueKind == JsonValueKind.Object)
            {
                var rules = new List<TemplateRule>();
                foreach (var p in templates.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) continue;
                    var rule = BuildRule(Normalize(p.Name), p.Value.GetString() ?? string.Empty);
                    if (rule is not null) rules.Add(rule);
                }
                // 更具体的模板（字面量更长）优先
                foreach (var rule in rules.OrderByDescending(r => r.Pattern.ToString().Length))
                {
                    var key = rule.Pattern.ToString();
                    if (key.StartsWith("\\A", StringComparison.Ordinal))
                    {
                        var first = key.Length > 2 ? key[2] : '\0';
                        if (first == '\\' || first == '(' || first == '[' || first == '.') AnyStart.Add(rule);
                        else
                        {
                            if (!ByFirstChar.TryGetValue(first, out var list)) ByFirstChar[first] = list = new List<TemplateRule>();
                            list.Add(rule);
                        }
                    }
                    else AnyStart.Add(rule);
                }
            }
        }
        catch
        {
            // 目录损坏时退回中文原文，不影响应用启动
        }
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    private static TemplateRule? BuildRule(string key, string translation)
    {
        var literal = new System.Text.StringBuilder();
        var pattern = new System.Text.StringBuilder("\\A");
        var map = new Dictionary<int, int>();
        var groups = 0;
        for (var i = 0; i < key.Length;)
        {
            if (key[i] == '{')
            {
                var close = key.IndexOf('}', i + 1);
                if (close > i + 1 && int.TryParse(key.AsSpan(i + 1, close - i - 1), out var index))
                {
                    pattern.Append(Regex.Escape(literal.ToString())).Append("(.*?)");
                    literal.Clear();
                    groups++;
                    if (!map.ContainsKey(index)) map[index] = groups;
                    i = close + 1;
                    continue;
                }
            }
            literal.Append(key[i]);
            i++;
        }
        pattern.Append(Regex.Escape(literal.ToString())).Append("\\z");
        var maxPlaceholder = map.Count == 0 ? -1 : map.Keys.Max();
        var groupMap = new int[maxPlaceholder + 1];
        for (var n = 0; n < groupMap.Length; n++) groupMap[n] = map.TryGetValue(n, out var g) ? g : 0;
        return new TemplateRule(new Regex(pattern.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant), translation, groupMap);
    }

    public static string Translate(string input)
    {
        var text = Normalize(input);
        if (Exact.TryGetValue(text, out var exactValue)) return Normalize(exactValue);

        IEnumerable<TemplateRule> candidates;
        if (text.Length > 1 && text[0] != '{' && ByFirstChar.TryGetValue(text[0], out var list)) candidates = list.Concat(AnyStart);
        else candidates = AnyStart;
        foreach (var rule in candidates)
        {
            var m = rule.Pattern.Match(text);
            if (!m.Success) continue;
            return Format(rule, m);
        }
        return input;
    }

    private static string Format(TemplateRule rule, Match match)
    {
        var t = rule.Translation;
        if (rule.GroupForPlaceholder.Length == 0) return Normalize(t);
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < t.Length;)
        {
            if (t[i] == '{')
            {
                var close = t.IndexOf('}', i + 1);
                if (close > i + 1 && int.TryParse(t.AsSpan(i + 1, close - i - 1), out var n) && n >= 0 && n < rule.GroupForPlaceholder.Length)
                {
                    var g = rule.GroupForPlaceholder[n];
                    if (g > 0 && g < match.Groups.Count) sb.Append(match.Groups[g].Value);
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(t[i]);
            i++;
        }
        return Normalize(sb.ToString());
    }
}
