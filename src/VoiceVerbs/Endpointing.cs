using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 言い終わりの判定で無音を待つ長さ。値と式の正本は Muse 側の
/// setup/voice/endpointing.py で、調整の口は do.py voice.wait。
/// あちらが個々のミリ秒まで展開した config を動詞 voice.wait で送り、
/// アプリが検証してから %LOCALAPPDATA%\wake-muse\voice\endpointing.json
/// へ原子的に書く（<see cref="VerbDispatcher"/>）。ここはそれを読むだけだ。
/// 台帳の概念は持ち込まない。利用者が触るのは倍率1つで、その展開は
/// 台帳を知っている手元の仕事になる。
///
/// 消費者は VoiceRuntime.Endpointing() → WakeWordListener →
/// UtteranceTracker で、発話のたびに更新時刻を見て読み直す。だから
/// 「もっと待って」と言った直後の一言から新しい待ちで聞ける。語尾は
/// 発話中だけ併走する文法なしの Vosk から来る。
///
/// 合言葉のあと「続きを待つ時間」（設定画面、既定1.5秒）とは別の待ちだ。
/// あちらは合言葉だけで通話へ行くか、続きの命令を録るかの分岐で、
/// こちらは録り始めた発話を無音のどこで言い終わりとみなすかになる。
/// この config は後者だけを持つ。
///
/// 式が2か所にある以上、片方だけ直して食い違うのが一番困る。数値は
/// テストで固定してあるので、値を変えるときは endpointing.py と
/// 両側のテストも一緒に直すこと。
/// </summary>
public sealed record EndpointingConfig
{
    public int BaseShortMs { get; init; } = 600;
    public double ShortUnderSec { get; init; } = 3.0;
    public int BaseMidMs { get; init; } = 950;
    public double MidUnderSec { get; init; } = 7.0;
    public int BaseLongMs { get; init; } = 1200;
    public int StrongContinuationMs { get; init; } = 900;
    public int WeakContinuationMs { get; init; } = 350;
    public int FillerMs { get; init; } = 700;
    public int CompleteMs { get; init; } = -100;
    public int MinMs { get; init; } = 450;
    public int MaxMs { get; init; } = 2600;
    public double Scale { get; init; } = 1.0;
    public double ScaleMin { get; init; } = 0.6;
    public double ScaleMax { get; init; } = 1.8;
    public int NoSpeechTimeoutMs { get; init; } = 4000;
    public int MaxUtteranceSec { get; init; } = 90;
    public int TailRecheckMs { get; init; } = 100;
    public int VadHangoverMs { get; init; } = 150;
    public EndpointingTails Tails { get; init; } = new();

    public static readonly EndpointingConfig Defaults = new();

    /// <summary>
    /// endpointing.json を読む。壊れている、または知らない schema なら組み込みの
    /// 既定値へ落ちる。設定ファイルの事故で音声入力自体が止まる形にはしない。
    /// 項目が1つ欠けているだけなら、その項目だけ既定値で埋める。
    /// </summary>
    public static EndpointingConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Defaults;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch { return Defaults; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Defaults;
            if (Number(root, "schema") is { } schema && (int)schema != 1) return Defaults;
            var d = Defaults;
            var config = new EndpointingConfig
            {
                BaseShortMs = Int(root, "base_short_ms", d.BaseShortMs),
                ShortUnderSec = Number(root, "short_under_sec") ?? d.ShortUnderSec,
                BaseMidMs = Int(root, "base_mid_ms", d.BaseMidMs),
                MidUnderSec = Number(root, "mid_under_sec") ?? d.MidUnderSec,
                BaseLongMs = Int(root, "base_long_ms", d.BaseLongMs),
                StrongContinuationMs = Int(root, "strong_continuation_ms", d.StrongContinuationMs),
                WeakContinuationMs = Int(root, "weak_continuation_ms", d.WeakContinuationMs),
                FillerMs = Int(root, "filler_ms", d.FillerMs),
                CompleteMs = Int(root, "complete_ms", d.CompleteMs),
                MinMs = Int(root, "min_ms", d.MinMs),
                MaxMs = Int(root, "max_ms", d.MaxMs),
                Scale = Number(root, "scale") ?? d.Scale,
                ScaleMin = Number(root, "scale_min") ?? d.ScaleMin,
                ScaleMax = Number(root, "scale_max") ?? d.ScaleMax,
                NoSpeechTimeoutMs = Int(root, "no_speech_timeout_ms", d.NoSpeechTimeoutMs),
                MaxUtteranceSec = Int(root, "max_utterance_sec", d.MaxUtteranceSec),
                TailRecheckMs = Int(root, "tail_recheck_ms", d.TailRecheckMs),
                VadHangoverMs = Int(root, "vad_hangover_ms", d.VadHangoverMs),
                Tails = root.TryGetProperty("tails", out var tails)
                        && tails.ValueKind == JsonValueKind.Object
                    ? new EndpointingTails
                    {
                        Strong = Words(tails, "strong", d.Tails.Strong),
                        Particle = Words(tails, "particle", d.Tails.Particle),
                        Weak = Words(tails, "weak", d.Tails.Weak),
                        Filler = Words(tails, "filler", d.Tails.Filler),
                        Complete = Words(tails, "complete", d.Tails.Complete),
                    }
                    : d.Tails,
            };
            // 手で直された値でも暴れないように、ここでだけ範囲へ寄せる
            return config with
            {
                Scale = Math.Clamp(config.Scale, config.ScaleMin, config.ScaleMax),
                MinMs = Math.Max(0, Math.Min(config.MinMs, config.MaxMs)),
            };
        }
    }

    /// <summary>
    /// 動詞 voice.wait がファイルへ書く前の検証。読み手の <see cref="Parse"/>
    /// はわざと緩くて、壊れたファイルでは既定値へ落ちる。でも書く側が同じ
    /// 緩さだと、壊れた config を1回受けただけで今効いている待ちが黙って
    /// 既定値へ戻ってしまう。だからこちらは弾いて、今のファイルを残す。
    ///
    /// 受け付けるのは endpointing.py の render_config が出す展開済みの形
    /// だけだ。項目の欠け、知らない schema、数値でない値、範囲の外の値は
    /// 全部断る。倍率の上限と下限（0.6〜1.8）はここにも書いてあるので、
    /// 手元で上限を広げるときはアプリ側も一緒に直すことになる。config の
    /// scale_min / scale_max をそのまま信じると、倍率50のような値が
    /// 読み手の寄せをすり抜けてしまうためだ。知らない項目は通す
    /// （_note や scale_step のような、手元だけが使う分がある）。
    /// </summary>
    public static bool TryValidate(JsonElement root, out EndpointingConfig config,
        out string? error)
    {
        config = Defaults;
        error = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "config は JSON オブジェクトで指定してください";
            return false;
        }
        if (Number(root, "schema") is not { } schema || schema != 1)
        {
            error = "config.schema は1だけを受け付けます";
            return false;
        }

        // (項目, 下限, 上限)。上限は「暴れない」ための柵で、調整の範囲では
        // ない。手元の既定値から大きく外れたものは、調整ではなく事故とみなす
        var ranges = new (string Name, double Low, double High)[]
        {
            ("base_short_ms", 50, 5000), ("short_under_sec", 0.1, 60),
            ("base_mid_ms", 50, 5000), ("mid_under_sec", 0.1, 120),
            ("base_long_ms", 50, 5000),
            ("strong_continuation_ms", 0, 5000), ("weak_continuation_ms", 0, 5000),
            ("filler_ms", 0, 5000), ("complete_ms", -1000, 1000),
            ("min_ms", 0, 5000), ("max_ms", 50, 10000),
            ("scale", 0.6, 1.8), ("scale_min", 0.6, 1.8), ("scale_max", 0.6, 1.8),
            ("no_speech_timeout_ms", 0, 30000), ("max_utterance_sec", 1, 600),
            ("tail_recheck_ms", 10, 1000), ("vad_hangover_ms", 0, 1000),
        };
        foreach (var (name, low, high) in ranges)
        {
            if (Number(root, name) is not { } value || !double.IsFinite(value))
            {
                error = $"config.{name} が無いか、数値ではありません（展開済みの config を送ってください）";
                return false;
            }
            if (value < low || value > high)
            {
                error = $"config.{name} は{low}〜{high}の範囲にしてください: {value}";
                return false;
            }
        }
        if (Number(root, "short_under_sec") >= Number(root, "mid_under_sec"))
        {
            error = "config.short_under_sec は mid_under_sec より小さくしてください";
            return false;
        }
        if (Number(root, "min_ms") > Number(root, "max_ms"))
        {
            error = "config.min_ms は max_ms 以下にしてください";
            return false;
        }
        if (Number(root, "scale_min") > Number(root, "scale_max")
            || Number(root, "scale") < Number(root, "scale_min")
            || Number(root, "scale") > Number(root, "scale_max"))
        {
            error = "config.scale は scale_min と scale_max の間に入れてください";
            return false;
        }

        if (!root.TryGetProperty("tails", out var tails)
            || tails.ValueKind != JsonValueKind.Object)
        {
            error = "config.tails がありません（展開済みの config を送ってください）";
            return false;
        }
        foreach (var name in new[] { "strong", "particle", "weak", "filler", "complete" })
        {
            if (!tails.TryGetProperty(name, out var words)
                || words.ValueKind != JsonValueKind.Array
                || words.GetArrayLength() is 0 or > 200
                || words.EnumerateArray().Any(w => w.ValueKind != JsonValueKind.String
                    || w.GetString()!.Length is 0 or > 32))
            {
                error = $"config.tails.{name} は空でない文字列の配列にしてください";
                return false;
            }
        }

        // ここまで通れば読み手の寄せは効かない。書く中身と読める中身が同じになる
        config = Parse(root.GetRawText());
        return true;
    }

    /// <summary>
    /// 代表例の待ち。do.py が返事に使う例と、発話の長さも語尾も同じもの。
    /// 数字が2か所で食い違うと「0.75秒待つ形です」と言いながら違う待ちで
    /// 聞くことになるので、例の定義も揃えてある。
    /// </summary>
    public Dictionary<string, object?> WaitMsExamples() => new()
    {
        ["短い命令"] = WaitMs(1.5, "音楽 を 止め て").Ms,
        ["ふつうの依頼"] = WaitMs(5.0, "わかる").Ms,
        ["けどで止まる"] = WaitMs(3.3, "字幕 な ん だ けど").Ms,
        ["長く考え中"] = WaitMs(9.0, "重なる から").Ms,
    };

    static double? Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
        && v.TryGetDouble(out var n) ? n : null;

    static int Int(JsonElement root, string name, int fallback) =>
        Number(root, name) is { } n ? (int)Math.Round(n) : fallback;

    static IReadOnlyList<string> Words(JsonElement root, string name, IReadOnlyList<string> fallback) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!).Where(w => w.Length > 0).ToList() is { Count: > 0 } words
                ? words : fallback
            : fallback;

    /// <summary>語尾の種別。strong / filler / weak / complete / neutral / none。</summary>
    public (string Kind, string Hit) ClassifyTail(string? text)
    {
        var words = Normalize(text);
        if (words.Count == 0) return ("none", "");
        var joined = string.Concat(words);
        var last = words[^1];
        foreach (var s in Tails.Filler)
            if (last == s || joined.EndsWith(s, StringComparison.Ordinal)) return ("filler", s);
        foreach (var s in Tails.Strong)
            if (joined.EndsWith(s, StringComparison.Ordinal)) return ("strong", s);
        // 語として独立して出た助詞だけ。語の中の「は」は数えない
        if (Tails.Particle.Contains(last)) return ("strong", last);
        foreach (var s in Tails.Complete)
            if (joined.EndsWith(s, StringComparison.Ordinal)) return ("complete", s);
        foreach (var s in Tails.Weak)
            if (joined.EndsWith(s, StringComparison.Ordinal)) return ("weak", s);
        return ("neutral", last);
    }

    static List<string> Normalize(string? text)
    {
        var t = (text ?? "").Normalize(NormalizationForm.FormKC).Replace("[unk]", " ");
        return Regex.Split(t, @"[\s、。,.?？!！]+").Where(w => w.Length > 0).ToList();
    }

    /// <summary>
    /// 無音がこの長さ続いたら言い終わりとみなす、というミリ秒と内訳。
    /// 待ち = clamp((土台(発話の長さ) + 語尾の加算) × 倍率, 下限, 上限)。
    /// 語尾が取れなければ長さだけの判定に自然に落ちる。
    /// </summary>
    public EndpointWait WaitMs(double speechSec, string? tailText = "")
    {
        var (baseMs, band) = speechSec < ShortUnderSec ? (BaseShortMs, "short")
            : speechSec < MidUnderSec ? (BaseMidMs, "mid")
            : (BaseLongMs, "long");
        var (kind, hit) = ClassifyTail(tailText);
        var add = kind switch
        {
            "strong" => StrongContinuationMs,
            "filler" => FillerMs,
            "weak" => WeakContinuationMs,
            "complete" => CompleteMs,
            _ => 0,
        };
        // 「音楽を止めて」は「て」で終わる言い切り。短い発話では弱い合図を
        // 数えない。ここを数えると一番多い短い命令が全部350ms遅くなる
        if (kind == "weak" && band == "short") add = 0;
        var raw = (baseMs + add) * Scale;
        var ms = (int)Math.Round(Math.Clamp(raw, MinMs, MaxMs));
        return new EndpointWait(ms, band, baseMs, kind, hit, add, Scale,
            ms != (int)Math.Round(raw));
    }
}

public sealed record EndpointWait(
    int Ms, string Band, int BaseMs, string TailKind, string TailHit, int TailMs,
    double Scale, bool Clamped);

public sealed record EndpointingTails
{
    public IReadOnlyList<string> Strong { get; init; } =
        ["けど", "けれど", "けども", "から", "ので", "のに", "たら", "れば",
         "ながら", "たり", "つつ", "というか", "っていうか", "とか", "やら"];
    public IReadOnlyList<string> Particle { get; init; } =
        ["は", "が", "を", "に", "へ", "も", "と", "の", "で"];
    public IReadOnlyList<string> Weak { get; init; } = ["て", "し", "てて", "って"];
    public IReadOnlyList<string> Filler { get; init; } =
        ["えっと", "えーと", "ええと", "あの", "あのー", "うーん", "うん",
         "まあ", "その", "なんか", "えー", "あー"];
    public IReadOnlyList<string> Complete { get; init; } =
        ["ください", "お願いします", "お願い", "です", "ます", "だよ", "ね", "よ", "かね", "かな"];
}

/// <summary>
/// 発話のたびに更新時刻を見て、変わっていたら読み直す。FileSystemWatcher を
/// 常駐させる必要は無く、これで「もっと待って」と言った直後の一言から新しい
/// 待ちで聞ける。ファイルが無い、または読めないときは組み込みの既定値。
/// </summary>
public sealed class EndpointingConfigLoader(string directory)
{
    readonly object _lock = new();
    EndpointingConfig _current = EndpointingConfig.Defaults;
    DateTime? _seen;
    bool _loaded;

    public string Path => System.IO.Path.Combine(directory, "endpointing.json");

    public EndpointingConfig Current()
    {
        DateTime? stamp;
        try { stamp = File.Exists(Path) ? File.GetLastWriteTimeUtc(Path) : null; }
        catch { stamp = null; }
        lock (_lock)
        {
            if (_loaded && stamp == _seen) return _current;
            _loaded = true;
            _seen = stamp;
            try { _current = stamp is null ? EndpointingConfig.Defaults
                        : EndpointingConfig.Parse(File.ReadAllText(Path)); }
            catch { _current = EndpointingConfig.Defaults; }
            return _current;
        }
    }
}
