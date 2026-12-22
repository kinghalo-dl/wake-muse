namespace WakeMuse.Core;

/// <summary>
/// 下部バーの色の目録と、使い手の設定の解決。色の正本は
/// docs/bar-colors.md の「調整後」の表で、ここの既定値はその表と
/// 1対1になっている。描く側（Views の BarPalette）はここから取る
/// だけで、数字を直接持たない。
///
/// 使い手が設定で変えられるのは色だけ（2026-12-22 作者）。
/// オーブ（ミュートボタン）と通話ボタンの既定色は 2026-12-22 に
/// 入れ替えた。作者が自分の設定で入れ替えた値が正で、オーブの
/// 青緑だった状態（待機・自分の声）は菫へ、通話の菫だった状態
/// （待機・開始中）は青緑へ。相手の声と通話中は元から菫で不変、
/// 赤（切る・ミュート）と琥珀（考え中）も不変。テーマ分けはしない
/// （2026-12-22 作者）。テーマは
/// 使い手が選ぶ物ではなく、その人の Muse の見た目で勝手に決まる
/// ので、色の設定は1組だけ持つ。保存は1組の辞書で、目録に無い
/// キーと壊れた値は Normalize で落とす。
/// </summary>
public static class BarColorCatalog
{
    public sealed record Entry(string Key, string Label, string DefaultHex);

    public static readonly IReadOnlyList<Entry> Entries = new[]
    {
        new Entry("DictIdle", "音声入力・待機", "#58A6FF"),
        new Entry("DictRecording", "音声入力・録音中", "#58A6FF"),
        new Entry("DictWaiting", "音声入力・待ち", "#FFB84D"),
        new Entry("DictSend", "音声入力・送信", "#58A6FF"),
        new Entry("DictFailed", "音声入力・失敗", "#5D6478"),
        new Entry("OrbIdle", "オーブ・待機", "#7C6CFF"),
        new Entry("OrbOwn", "オーブ・自分の声", "#7C6CFF"),
        new Entry("OrbOther", "オーブ・相手の声", "#7C6CFF"),
        new Entry("OrbThinking", "オーブ・考え中", "#FFB84D"),
        new Entry("OrbInCall", "オーブ・通話中", "#7C6CFF"),
        new Entry("OrbMuted", "オーブ・ミュート", "#FF5C6C"),
        new Entry("CallIdle", "通話・待機", "#3ED6C5"),
        new Entry("CallStarting", "通話・開始中", "#3ED6C5"),
        new Entry("CallActive", "通話・通話中", "#FF5C6C"),
        new Entry("Tool", "歯車・パネル", "#5D6478"),
        new Entry("PanelOpen", "パネル・開いている", "#7C6CFF"),
        new Entry("JobStop", "停止", "#FF5C6C"),
        new Entry("Blocked", "押せない状態", "#5D6478"),
    };

    public static bool IsKey(string? key) =>
        key is not null && Entries.Any(e => e.Key == key);

    /// <summary>"#RRGGBB" と "RRGGBB" を受け、正規形 "#RRGGBB"（大文字）へ。</summary>
    public static bool TryNormalizeHex(string? raw, out string hex)
    {
        hex = "";
        var t = (raw ?? "").Trim();
        if (t.StartsWith("#")) t = t[1..];
        if (t.Length != 6) return false;
        foreach (var c in t)
            if (!Uri.IsHexDigit(c)) return false;
        hex = "#" + t.ToUpperInvariant();
        return true;
    }

    /// <summary>1組の辞書から、目録の全キー分の色を解決する。
    /// 欠けたキーと壊れた値は既定へ落ちる。</summary>
    public static Dictionary<string, string> Resolve(AppSettings settings)
    {
        var over = settings.BarColors;
        var result = new Dictionary<string, string>();
        foreach (var e in Entries)
            result[e.Key] = over is not null
                && over.TryGetValue(e.Key, out var v)
                && TryNormalizeHex(v, out var hex)
                ? hex : e.DefaultHex;
        return result;
    }

    /// <summary>
    /// テーマ別に持っていた旧設定（BarColorsDark／BarColorsLight）から
    /// 1組への移行。今のテーマで効いている方を正として、その値が
    /// 既定と違う分だけを1組へ写し、旧辞書は空にする。1組が既に
    /// あれば何もしない。戻り値は移行したかどうか。
    /// </summary>
    public static bool MigrateLegacy(AppSettings settings, bool light)
    {
        if (settings.BarColors is { Count: > 0 }) return false;
        var legacy = light ? settings.BarColorsLight : settings.BarColorsDark;
        if (legacy is not { Count: > 0 }) return false;
        var over = new Dictionary<string, string>();
        foreach (var e in Entries)
            if (legacy.TryGetValue(e.Key, out var v)
                && TryNormalizeHex(v, out var hex) && hex != e.DefaultHex)
                over[e.Key] = hex;
        settings.BarColors = over;
        settings.BarColorsDark = new();
        settings.BarColorsLight = new();
        return true;
    }

    /// <summary>保存前の掃除。目録に無いキーと壊れた値を落とし、
    /// 値は正規形へそろえる。</summary>
    public static Dictionary<string, string> Clean(Dictionary<string, string>? source)
    {
        var result = new Dictionary<string, string>();
        if (source is null) return result;
        foreach (var (key, value) in source)
            if (IsKey(key) && TryNormalizeHex(value, out var hex))
                result[key] = hex;
        return result;
    }
}
