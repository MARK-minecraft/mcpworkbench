using System.Text;

namespace McpWorkbench.Core;

public sealed class DiffLine
{
    /// <summary>ctx | add | del | hunk</summary>
    public string Kind { get; set; } = "ctx";
    public string Text { get; set; } = string.Empty;
    public int? OldLine { get; set; }
    public int? NewLine { get; set; }
}

public static class TextDiff
{
    /// <summary>基于 LCS 的行级 unified diff（上下文 3 行）。无差异返回空列表。</summary>
    public static List<DiffLine> Unified(string? oldText, string? newText, int context = 3)
    {
        var a = SplitLines(oldText);
        var b = SplitLines(newText);
        var n = a.Count;
        var m = b.Count;

        // 先剥离公共前后缀，避免大文件在未变化时构建 O(n*m) 表
        var prefix = 0;
        while (prefix < n && prefix < m && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < n - prefix && suffix < m - prefix && a[n - 1 - suffix] == b[m - 1 - suffix]) suffix++;

        var midA = a.GetRange(prefix, n - prefix - suffix);
        var midB = b.GetRange(prefix, m - prefix - suffix);
        var na = midA.Count;
        var nb = midB.Count;

        var lcs = new int[na + 1, nb + 1];
        for (var i = na - 1; i >= 0; i--)
        {
            for (var j = nb - 1; j >= 0; j--)
            {
                lcs[i, j] = midA[i] == midB[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        // op: 0 equal, -1 delete, +1 insert
        var ops = new List<(int Op, string Text, int OldNo, int NewNo)>(n + m);
        var x = 0;
        var y = 0;
        var oldNo = 1;
        var newNo = 1;
        // 前缀
        for (var k = 0; k < prefix; k++) ops.Add((0, a[k], oldNo++, newNo++));
        while (x < na && y < nb)
        {
            if (midA[x] == midB[y])
            {
                ops.Add((0, midA[x], prefix + x + 1, prefix + y + 1));
                x++; y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                ops.Add((-1, midA[x], prefix + x + 1, prefix + y + 1));
                x++;
            }
            else
            {
                ops.Add((1, midB[y], prefix + x + 1, prefix + y + 1));
                y++;
            }
        }
        while (x < na) { ops.Add((-1, midA[x], prefix + x + 1, prefix + y + 1)); x++; }
        while (y < nb) { ops.Add((1, midB[y], prefix + x + 1, prefix + y + 1)); y++; }
        // 后缀
        for (var k = 0; k < suffix; k++)
        {
            ops.Add((0, a[n - suffix + k], n - suffix + k + 1, m - suffix + k + 1));
        }

        if (!ops.Any(o => o.Op != 0)) return new List<DiffLine>();

        // 取变更块及其上下文，合并重叠区间
        var changed = new List<int>();
        for (var i = 0; i < ops.Count; i++) if (ops[i].Op != 0) changed.Add(i);
        var ranges = new List<(int Start, int End)>();
        foreach (var idx in changed)
        {
            var start = Math.Max(0, idx - context);
            var end = Math.Min(ops.Count - 1, idx + context);
            if (ranges.Count > 0 && start <= ranges[^1].End + 1)
                ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, end));
            else
                ranges.Add((start, end));
        }

        var result = new List<DiffLine>();
        foreach (var (start, end) in ranges)
        {
            var slice = ops.GetRange(start, end - start + 1);
            var oldStart = slice.First(o => o.OldNo > 0).OldNo;
            var newStart = slice.First(o => o.NewNo > 0).NewNo;
            var oldCount = slice.Count(o => o.Op != 1);
            var newCount = slice.Count(o => o.Op != -1);
            result.Add(new DiffLine
            {
                Kind = "hunk",
                Text = $"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@"
            });
            foreach (var op in slice)
            {
                result.Add(new DiffLine
                {
                    Kind = op.Op == 0 ? "ctx" : op.Op < 0 ? "del" : "add",
                    Text = (op.Op == 0 ? "  " : op.Op < 0 ? "- " : "+ ") + op.Text,
                    OldLine = op.Op != 1 ? op.OldNo : null,
                    NewLine = op.Op != -1 ? op.NewNo : null
                });
            }
        }
        return result;
    }

    private static List<string> SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }
}

public static class UnifiedDiff
{
    public static string ToText(IEnumerable<DiffLine> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines) sb.AppendLine(line.Text);
        return sb.ToString();
    }
}
