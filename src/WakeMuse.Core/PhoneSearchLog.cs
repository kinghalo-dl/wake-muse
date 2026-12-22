using System.Text;
using System.Text.Json;

namespace WakeMuse.Core;

/// <summary>
/// 電話ボタン探索の記録を、ログの1行ずつへ整える。探索そのものは
/// ここでは行わない。受け取った結果を並べるだけなので、候補の条件も
/// 点数も変えない。
/// </summary>
public static class PhoneSearchLog
{
    public static IReadOnlyList<string> Format(string side, string? json)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            lines.Add($"phone search side={side} empty");
            return lines;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var w = Num(root, "w");
            var h = Num(root, "h");
            var picked = root.TryGetProperty("picked", out var p) && p.ValueKind == JsonValueKind.Object
                ? Label(p) + " score=" + Num(p, "score")
                : "-";
            lines.Add($"phone search side={side} view={w}x{h} picked={picked}");
            if (root.TryGetProperty("cands", out var cands) && cands.ValueKind == JsonValueKind.Array)
                foreach (var c in cands.EnumerateArray())
                    lines.Add($"phone search side={side} cand {Button(c)}");
            if (root.TryGetProperty("rejected", out var rejected) && rejected.ValueKind == JsonValueKind.Array)
                foreach (var c in rejected.EnumerateArray())
                    lines.Add($"phone search side={side} reject {Button(c)} why={Text(c, "why")}");
        }
        catch (Exception ex)
        {
            lines.Add($"phone search side={side} unreadable {ex.GetType().Name}");
        }
        return lines;
    }

    static string Button(JsonElement c) =>
        $"label={Label(c)} top={Num(c, "top")} left={Num(c, "left")} w={Num(c, "w")} h={Num(c, "h")}"
        + $" off={(Flag(c, "off") ? 1 : 0)} score={Num(c, "score")} parts={Text(c, "parts")}";

    static string Label(JsonElement c)
    {
        var text = Text(c, "label").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length == 0 ? "-" : text;
    }

    static string Text(JsonElement c, string name) =>
        c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string Num(JsonElement c, string name) =>
        c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
            : "-";

    static bool Flag(JsonElement c, string name) =>
        c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
