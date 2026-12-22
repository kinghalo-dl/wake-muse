using System.Text;
using System.Text.RegularExpressions;

namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 「触ってよい範囲」で切ってあるカテゴリの値を、外へ出る直前に落とす。
///
/// 実行の判定は BridgeEngine が1か所でやるが、値の漏れ方は別だ。音量の
/// 動詞を切っても、状態確認の中身、中継の context_json、発話に添える
/// 1行、他の動詞の結果に同梱する状態、棚卸しの今の音量、ハートビートの
/// 前面の題名、非常用ログに残った古い結果から同じ値が読めてしまう。
/// 出口ごとに音量だけ消す形にすると、後で足した出口からまた漏れるので、
/// 「どの項目がどのカテゴリの値か」の表をここ1つに置き、出口は全部
/// ここを通す。
///
/// 値は null にして、落としたこと自体は scope_redacted に残す。黙って
/// 消えると、取れなかったのか切ってあるのかが Muse に分からず、
/// 「何も鳴っていません」のような嘘の返事になる。設定そのもの
/// （温める先、権限レベルなど）は観測した値ではないので落とさない。
///
/// 判定は採取した瞬間ではなく出す瞬間の設定でやる。保持分は設定を
/// 変える前に取ったものかもしれないためだ。
/// </summary>
public static class ScopedValues
{
    public const string Media = "media";
    public const string Volume = "volume";
    public const string Weather = "weather";
    public const string Status = "status";
    public const string Voice = "voice";

    public static string Label(string category) => category switch
    {
        Media => "再生", Volume => "音量", Weather => "天気",
        Status => "状態と一覧", Voice => "音声の設定", _ => category,
    };

    /// <summary>
    /// 項目名と、その値が属するカテゴリ。複数に属する項目は、どれか1つでも
    /// 切ってあれば落とす（温めの窓の題名は、再生の話でもあり窓の話でもある）。
    /// 新しい項目を足したらここにも足すこと。表に無い項目は素通しになる。
    /// </summary>
    static readonly (string Field, string[] Categories)[] Fields =
    {
        // 再生
        ("media", new[] { Media }),
        ("media_unavailable", new[] { Media }),
        ("sessions", new[] { Media }),
        // 音量
        ("volume", new[] { Volume }),
        ("muted", new[] { Volume }),
        ("current_volume", new[] { Volume }),
        ("volume_before", new[] { Volume }),
        ("volume_after", new[] { Volume }),
        ("muted_before", new[] { Volume }),
        // 状態と一覧。前面とモニターと窓の並びはこのカテゴリの値で、
        // ここが切れていない限り今までどおり残る
        ("foreground", new[] { Status }),
        ("foreground_before", new[] { Status }),
        ("foreground_rect", new[] { Status }),
        ("monitor_of_foreground", new[] { Status }),
        ("windows", new[] { Status }),
        ("monitors", new[] { Status }),
        ("fg_title", new[] { Status }),
        ("window_title", new[] { Status, Media }),
    };

    static IReadOnlyList<string> CategoriesOf(string field) =>
        Fields.FirstOrDefault(f => f.Field == field).Categories ?? Array.Empty<string>();

    public static bool IsOff(IReadOnlySet<string>? disabled, string category) =>
        disabled is not null && disabled.Contains(category);

    /// <summary>
    /// 辞書（入れ子含む）から切ってあるカテゴリの値を落とし、落とした分を
    /// 最上位の scope_redacted へまとめる。何も落とさなければ1つも変えない。
    /// 範囲がオフのときは disabled が空なので、ここは素通しになる。
    /// </summary>
    public static Dictionary<string, object?> Redact(
        Dictionary<string, object?> data, IReadOnlySet<string>? disabled)
    {
        if (disabled is null || disabled.Count == 0) return data;
        var dropped = new Dictionary<string, SortedSet<string>>();
        RedactInto(data, disabled, dropped);
        if (dropped.Count == 0) return data;
        MergeMarker(data, dropped);
        return data;
    }

    static void RedactInto(Dictionary<string, object?> data,
        IReadOnlySet<string> disabled, Dictionary<string, SortedSet<string>> dropped)
    {
        foreach (var key in data.Keys.ToList())
        {
            if (key == "scope_redacted") continue;
            var off = CategoriesOf(key).Where(disabled.Contains).ToList();
            if (off.Count > 0)
            {
                data[key] = null;
                foreach (var category in off)
                {
                    if (!dropped.TryGetValue(category, out var fields))
                        dropped[category] = fields = new SortedSet<string>();
                    fields.Add(key);
                }
                continue;
            }
            switch (data[key])
            {
                case Dictionary<string, object?> nested:
                    RedactInto(nested, disabled, dropped);
                    break;
                case IEnumerable<object?> list:
                    foreach (var item in list)
                        if (item is Dictionary<string, object?> entry)
                            RedactInto(entry, disabled, dropped);
                    break;
            }
        }
    }

    /// <summary>
    /// 落とした印。既に印がある辞書へ後から項目が足される形（status が
    /// スナップショットへ窓とモニターを足す）でも、印は1つに畳む。
    /// </summary>
    static void MergeMarker(Dictionary<string, object?> data,
        Dictionary<string, SortedSet<string>> dropped)
    {
        var existing = data.TryGetValue("scope_redacted", out var raw)
                       && raw is List<object?> list ? list : new List<object?>();
        foreach (var item in existing.OfType<Dictionary<string, object?>>())
        {
            if (item.TryGetValue("category", out var c) && c is string category
                && item.TryGetValue("fields", out var f) && f is IEnumerable<object?> fields)
            {
                if (!dropped.TryGetValue(category, out var set))
                    dropped[category] = set = new SortedSet<string>();
                foreach (var field in fields.OfType<string>()) set.Add(field);
            }
        }
        data["scope_redacted"] = dropped
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => (object?)new Dictionary<string, object?>
            {
                ["category"] = p.Key,
                ["label"] = Label(p.Key),
                ["fields"] = p.Value.Cast<object?>().ToList(),
                ["note"] = $"{Label(p.Key)}は「触ってよい範囲」の外です。"
                           + "値が取れなかったのではなく、利用者が切っています。"
                           + "要るなら利用者に聞いてください。別の経路で回り込まないでください。",
            }).ToList();
    }

    /// <summary>辞書に付いている印から、落としたカテゴリを読む（読み手の分岐用）。</summary>
    public static IReadOnlySet<string> RedactedCategories(Dictionary<string, object?> data) =>
        data.TryGetValue("scope_redacted", out var raw) && raw is List<object?> list
            ? list.OfType<Dictionary<string, object?>>()
                .Select(i => i.TryGetValue("category", out var c) ? c as string : null)
                .Where(c => c is not null).Cast<string>().ToHashSet()
            : new HashSet<string>();

    // ── 文字のまま残っている分（非常用ログ） ───────────────────────────────
    // ログ行は結果の JSON と、発話に添えた状態の1行の写しだ。新しい結果は
    // 出る前に落ちているが、範囲を入れる前に書かれた行が残っている。
    // JSON の項目は値の形（数・文字・オブジェクト・配列）を読み飛ばして
    // null へ置き換え、1行の方は「範囲外」と読める形に直す。

    public static string RedactText(string text, IReadOnlySet<string>? disabled)
    {
        if (disabled is null || disabled.Count == 0 || text.Length == 0) return text;
        var fields = Fields
            .Where(f => f.Categories.Any(disabled.Contains))
            .Select(f => f.Field).ToHashSet();
        var result = RedactJsonFields(text, fields);
        if (disabled.Contains(Volume))
            result = Regex.Replace(result, @"音量\d+(?:\(消音\))?", "音量=範囲外");
        if (disabled.Contains(Media))
        {
            result = Regex.Replace(result,
                @"(?:再生中|一時停止|停止)=(?:「[^」]*」)?\([^)]*\)", "再生=範囲外");
            result = Regex.Replace(result, @"再生=(?:なし|不明)", "再生=範囲外");
        }
        if (disabled.Contains(Status))
        {
            result = Regex.Replace(result, @"前面=\S+「[^」]*」", "前面=範囲外");
        }
        return result;
    }

    static string RedactJsonFields(string text, HashSet<string> fields)
    {
        if (fields.Count == 0) return text;
        var output = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '"' && ReadJsonString(text, i, out var key, out var afterKey))
            {
                var j = SkipSpace(text, afterKey);
                if (fields.Contains(key) && j < text.Length && text[j] == ':')
                {
                    var valueStart = SkipSpace(text, j + 1);
                    if (SkipJsonValue(text, valueStart, out var valueEnd))
                    {
                        output.Append(text, i, valueStart - i).Append("null");
                        i = valueEnd;
                        continue;
                    }
                }
            }
            output.Append(text[i++]);
        }
        return output.ToString();
    }

    static int SkipSpace(string text, int i)
    {
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        return i;
    }

    static bool ReadJsonString(string text, int start, out string value, out int after)
    {
        value = "";
        after = start;
        if (start >= text.Length || text[start] != '"') return false;
        var sb = new StringBuilder();
        for (var i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length) { sb.Append(text[++i]); continue; }
            if (text[i] == '"') { value = sb.ToString(); after = i + 1; return true; }
            if (text[i] == '\n') return false;
            sb.Append(text[i]);
        }
        return false;
    }

    /// <summary>JSON の値1つを読み飛ばす。入れ子のオブジェクトと配列も数える。</summary>
    static bool SkipJsonValue(string text, int start, out int after)
    {
        after = start;
        if (start >= text.Length) return false;
        if (text[start] == '"') return ReadJsonString(text, start, out _, out after);
        if (text[start] is '{' or '[')
        {
            var depth = 0;
            for (var i = start; i < text.Length; i++)
            {
                if (text[i] == '"')
                {
                    if (!ReadJsonString(text, i, out _, out var next)) return false;
                    i = next - 1;
                    continue;
                }
                if (text[i] is '{' or '[') depth++;
                else if (text[i] is '}' or ']')
                {
                    if (--depth == 0) { after = i + 1; return true; }
                }
            }
            return false;   // 途中で切れたログ。残りはそのまま置く
        }
        var end = start;
        while (end < text.Length && text[end] is not (',' or '}' or ']' or '\n' or '\r')) end++;
        if (end == start) return false;
        after = end;
        return true;
    }
}
