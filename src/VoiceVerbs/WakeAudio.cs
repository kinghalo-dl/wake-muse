using System.Text.Json;

namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 合言葉の感度の調整値。voice フォルダの wake-sensitivity.json が正本で、
/// 調整の口は voice.sensitivity（「もっと敏感に」「誤爆が多い」）。
/// 部屋とマイクで最適が違うので、再ビルドなしで利用者の Muse が
/// 会話で合わせられる形にしてある。ファイルが無ければ組み込みの既定値。
///
/// 2026-12-19 の実測が既定値の根拠。本人が布団から通話と同じ音量で呼んだ
/// 回は、信頼度しきい値で落とされたのではなく、Vosk が「ミュー」を
/// 認識できず「ズ:0.373」だけ残っていた（生ピーク0.014。声を張った回は
/// 0.033で0.797）。つまりしきい値を下げる手はこの回には効かず、
/// 効くのは認識器へ渡す音の整え方と、拾い損ねた発話の聞き直しの方だ。
/// </summary>
public sealed record WakeSensitivityConfig
{
    public int Schema { get; init; } = 1;
    /// <summary>常時聞き取りの自動増幅の上限。32では生ピーク0.005の声が水準に届かなかった。</summary>
    public double MaxGain { get; init; } = 64;
    /// <summary>聞き直しで高域を持ち上げる量。布団や距離で落ちた分を戻す。0で無効。</summary>
    public double Shelf { get; init; } = 1.5;
    /// <summary>拾い損ねた発話区間を、正規化して聞き直すか。</summary>
    public bool Redecode { get; init; } = true;
    /// <summary>
    /// 聞き直しで合言葉とみなす信頼度の下限。常時聞き取りのしきい値とは
    /// 別に持つ。聞き直しは「声らしい区間の頭に合言葉がある回」だけを
    /// 見るので、同じ数字でも誤爆の母数がずっと小さい。
    /// </summary>
    public double RedecodeConfidence { get; init; } = 0.42;
    /// <summary>仮想マイク（NGENUITY等）より実マイクを先に掴むか。</summary>
    public bool PreferPhysicalMic { get; init; } = true;

    public static readonly WakeSensitivityConfig Defaults = new();

    public WakeSensitivityConfig Clamped() => this with
    {
        MaxGain = Math.Clamp(MaxGain, 4, 256),
        Shelf = Math.Clamp(Shelf, 0, 4),
        RedecodeConfidence = Math.Clamp(RedecodeConfidence, 0.2, 0.9),
    };

    public static WakeSensitivityConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Defaults;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return TryRead(doc.RootElement, out var config) ? config : Defaults;
        }
        catch { return Defaults; }
    }

    public static bool TryValidate(JsonElement root, out WakeSensitivityConfig config, out string? error)
    {
        if (TryRead(root, out config)) { error = null; return true; }
        error = "wake-sensitivity の形が読めません（schema=1、max_gain / shelf / redecode / "
                + "redecode_confidence / prefer_physical_mic）";
        return false;
    }

    static bool TryRead(JsonElement root, out WakeSensitivityConfig config)
    {
        config = Defaults;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("schema", out var schema)
            && (schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1)) return false;
        double Num(string name, double fallback) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
        bool Flag(string name, bool fallback) =>
            root.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : fallback;
        config = new WakeSensitivityConfig
        {
            MaxGain = Num("max_gain", Defaults.MaxGain),
            Shelf = Num("shelf", Defaults.Shelf),
            Redecode = Flag("redecode", Defaults.Redecode),
            RedecodeConfidence = Num("redecode_confidence", Defaults.RedecodeConfidence),
            PreferPhysicalMic = Flag("prefer_physical_mic", Defaults.PreferPhysicalMic),
        }.Clamped();
        return true;
    }

    public Dictionary<string, object?> ToJson() => new()
    {
        ["schema"] = 1,
        ["max_gain"] = MaxGain,
        ["shelf"] = Shelf,
        ["redecode"] = Redecode,
        ["redecode_confidence"] = RedecodeConfidence,
        ["prefer_physical_mic"] = PreferPhysicalMic,
    };
}

/// <summary>
/// wake-sensitivity.json を更新時刻で読み直す。endpointing.json と同じ形で、
/// こちらだけファイルの確認そのものを間引く。聞き取り側は50msチャンクの
/// たびに Current() を呼ぶので、間引かないと File.Exists と更新時刻の
/// 取得が毎秒20回、常駐している間ずっと走る。
///
/// 間引きは1秒まで。「もっと敏感に」が次の一言から効く約束は壊せないので、
/// 長くはしない。区間の判定が感度を読むのは発話が終わってから（短い回でも
/// 言い始めから無音450msを挟む）ため、設定を書いてすぐ呼びかけても、
/// 判定の時点では1秒の窓はほぼ過ぎている。初回は間引かず必ず読む
/// （voice.sensitivity は書いた直後に新しいローダーで読み返して返す）。
/// </summary>
public sealed class WakeSensitivityConfigLoader(string directory)
{
    const long CheckIntervalMs = 1000;
    readonly object _lock = new();
    DateTime? _stamp;
    bool _read;
    long _checkedMs;
    WakeSensitivityConfig _current = WakeSensitivityConfig.Defaults;

    public string Path => System.IO.Path.Combine(directory, "wake-sensitivity.json");

    public WakeSensitivityConfig Current()
    {
        // 認識ワーカーとキャプチャのコールバックの両方から呼ばれる。
        // 間引きの判定と読み直しを分けないよう、ここは1つのロックで囲む
        lock (_lock)
        {
            var now = Environment.TickCount64;
            if (_read && now - _checkedMs < CheckIntervalMs) return _current;
            _checkedMs = now;
            try
            {
                var stamp = File.Exists(Path) ? File.GetLastWriteTimeUtc(Path) : (DateTime?)null;
                if (_read && stamp == _stamp) return _current;
                _read = true;
                _stamp = stamp;
                _current = stamp is null ? WakeSensitivityConfig.Defaults
                    : WakeSensitivityConfig.Parse(File.ReadAllText(Path));
            }
            catch
            {
                // 読めなかった回も「確認した」ことにする。そうしないと、
                // 転び続ける環境でだけ間引きが効かず毎チャンク試し直す
                _read = true;
                _current = WakeSensitivityConfig.Defaults;
            }
            return _current;
        }
    }
}

/// <summary>
/// 認識器へ渡す前の音の整え。16kHzモノラル16bitを前提に、チャンク境界で
/// 状態が切れないようフィルタの状態を持つ。
///
/// 通話側が遠い声でも会話できるのは、Chromium のエコーキャンセル・
/// ノイズ抑制・自動ゲインに、こちらが足したコンプレッサーと250%の
/// ゲインを通って、文脈を持つ大きな認識器へ届くからだ。合言葉側は
/// 小さいオフライン認識器に半秒の単語だけなので、同じ土俵にはならない。
/// こちらで稼げるのは、低域の部屋ノイズを切ること、布団や距離で
/// 落ちた高域を戻すこと、水準を認識器の読みやすい所へ寄せることまで。
/// </summary>
public sealed class WakeAudioFilter(int sampleRate = 16000)
{
    readonly int _sampleRate = sampleRate;
    double _hpY, _hpX;
    double _lp1, _lp2;

    /// <summary>90Hzのハイパス。部屋の低域（空調・振動）が増幅の包絡を掴むのを防ぐ。</summary>
    public void HighPassInPlace(byte[] pcm)
    {
        var a = Math.Exp(-2 * Math.PI * 90 / _sampleRate);
        for (var i = 0; i + 2 <= pcm.Length; i += 2)
        {
            var x = (short)(pcm[i] | (pcm[i + 1] << 8)) / 32768.0;
            _hpY = a * (_hpY + x - _hpX);
            _hpX = x;
            Write(pcm, i, _hpY);
        }
    }

    /// <summary>
    /// 高域を持ち上げる棚。1.2kHzより上を shelf 倍ぶん足す。布団越しや
    /// 遠距離では高域から落ちて「ミュー」の鼻音と母音の境目が消えるので、
    /// 聞き直しの回だけ強めに掛ける（常時掛けると、近い声では逆に
    /// 歯擦音が立って信頼度が少し落ちた。2026-12-19 合成音声で実測）。
    /// </summary>
    public double[] Shelf(IReadOnlyList<double> xs, double shelf)
    {
        var a = 1 - Math.Exp(-2 * Math.PI * 1200 / _sampleRate);
        var output = new double[xs.Count];
        for (var i = 0; i < xs.Count; i++)
        {
            _lp1 += a * (xs[i] - _lp1);
            _lp2 += a * (_lp1 - _lp2);
            output[i] = xs[i] + shelf * (xs[i] - _lp2);
        }
        return output;
    }

    internal static void Write(byte[] pcm, int i, double v)
    {
        var o = (short)Math.Clamp(Math.Round(v * 32767), -32768, 32767);
        pcm[i] = (byte)(o & 0xFF);
        pcm[i + 1] = (byte)((o >> 8) & 0xFF);
    }

    public static double[] ToSamples(IEnumerable<byte[]> pcms)
    {
        var xs = new List<double>();
        foreach (var pcm in pcms)
            for (var i = 0; i + 2 <= pcm.Length; i += 2)
                xs.Add((short)(pcm[i] | (pcm[i + 1] << 8)) / 32768.0);
        return xs.ToArray();
    }

    /// <summary>
    /// 聞き直し用に区間を整える。ハイパス→高域の棚→区間のピークで
    /// 正規化し、前後に無音を足す。常時聞き取りの増幅は「今のチャンク
    /// まで」しか知らないので、言い始めの小さい部分はどうしても
    /// 中途半端な水準で認識器へ入る。区間が全部見えている聞き直しでは、
    /// 声全体をちょうどいい大きさに置き直せる。ここが一番効いた。
    /// 無音のパッドは、認識器の末尾判定に区間の端を切らせないため。
    /// </summary>
    public static byte[] PrepareRedecode(IReadOnlyList<byte[]> rawChunks, double shelf,
        int sampleRate = 16000, int padMs = 300)
    {
        var xs = ToSamples(rawChunks);
        if (xs.Length == 0) return Array.Empty<byte>();
        var filter = new WakeAudioFilter(sampleRate);
        // ハイパスはサンプル列のまま掛ける（16bitへ丸めてから棚を掛けると、
        // 小さい声では量子化の段差まで持ち上がる）
        var a = Math.Exp(-2 * Math.PI * 90.0 / sampleRate);
        double y = 0, xp = 0;
        for (var i = 0; i < xs.Length; i++)
        {
            y = a * (y + xs[i] - xp);
            xp = xs[i];
            xs[i] = y;
        }
        if (shelf > 0) xs = filter.Shelf(xs, shelf);
        var peak = xs.Max(x => Math.Abs(x));
        if (peak <= 0) return Array.Empty<byte>();
        var gain = 0.9 / peak;
        var pad = sampleRate * padMs / 1000;
        var pcm = new byte[(xs.Length + pad * 2) * 2];
        for (var i = 0; i < xs.Length; i++)
            Write(pcm, (i + pad) * 2, xs[i] * gain);
        return pcm;
    }
}

/// <summary>
/// 声らしい区間の切り出し。聞き直しを「いつ」やるかだけを決める純粋な部品。
///
/// 合図は2つある。区間が1.1秒続いた時点の早い聞き直し（「ミューズ、
/// 今日の天気は」のように続きが長い回で、言い終わるまで待たずに拾って
/// 録音へ繋ぐため）と、無音が450ms続いて区間が閉じた時点の聞き直し
/// （合言葉だけ、または短い命令の回）。物音1つ（声の合計が200ms未満）は
/// 区間にしない。動画や配信の声でも区間はできるが、聞き直しが発火と
/// みなすのは区間の頭に合言葉がある回だけで、文の途中に出た近い音は
/// 数えない。呼びかけは必ず区間の頭に来るからだ。
/// </summary>
public sealed class SpeechSegmentTracker
{
    public const int EarlyAfterMs = 1100;
    public const int EndSilenceMs = 450;
    public const int MinVoicedMs = 200;
    /// <summary>合言葉が区間の頭からこの時間以内に始まった回だけ発火とみなす。</summary>
    public const int WakeAtHeadMs = 1500;

    long _startMs = -1;
    long _lastVoicedEndMs;
    long _voicedMs;
    bool _earlyDone;

    public enum Signal { None, Early, Ended }

    /// <summary>チャンクを1つ進める。返る区間は聞き直すべき音の範囲（音の時刻）。</summary>
    public (Signal Signal, long FromMs, long ToMs, long VoicedMs) Advance(
        long startMs, long endMs, bool loud)
    {
        if (loud)
        {
            if (_startMs < 0) { _startMs = startMs; _voicedMs = 0; _earlyDone = false; }
            _voicedMs += endMs - startMs;
            _lastVoicedEndMs = endMs;
            if (!_earlyDone && endMs - _startMs >= EarlyAfterMs && _voicedMs >= MinVoicedMs)
            {
                _earlyDone = true;
                return (Signal.Early, _startMs, endMs, _voicedMs);
            }
            return (Signal.None, 0, 0, 0);
        }
        if (_startMs >= 0 && endMs - _lastVoicedEndMs >= EndSilenceMs)
        {
            var result = _voicedMs >= MinVoicedMs
                ? (Signal.Ended, _startMs, _lastVoicedEndMs, _voicedMs)
                : (Signal.None, 0L, 0L, 0L);
            _startMs = -1;
            _voicedMs = 0;
            _earlyDone = false;
            return result;
        }
        return (Signal.None, 0, 0, 0);
    }

    public void Reset()
    {
        _startMs = -1;
        _voicedMs = 0;
        _earlyDone = false;
    }
}

/// <summary>
/// 録音デバイスの試す順。名前とIDだけの純粋な並べ替えにして、実機の
/// デバイス列挙なしで確かめられるようにしてある。
///
/// 2026-12-19 の実機では、ミキサーの選択も Windows の既定も NGENUITY の
/// 仮想マイクで、合言葉はそれを掴んでいた。仮想マイクはアプリ側の
/// ノイズ処理を通った音で、無音時の水準が不自然に平らだった（8秒で
/// RMSがほぼ一定、実マイクには部屋の音が残っていた）。配信のマイクと
/// しては正しい選択でも、遠くの小さい声を拾う合言葉には、処理前の
/// 実マイクの方が向く。だから「設定で名指しされた仮想マイク」も、
/// 実マイクが居るなら後ろへ回せるようにしてある（preferPhysical）。
/// 名指しが実マイクの回と、実マイクが居ない回は今まで通り。
/// </summary>
public static class CaptureDeviceOrder
{
    public static int Penalty(string? name)
    {
        var n = (name ?? "").ToLowerInvariant();
        if (n.Contains("virtual") || n.Contains("broadcast") || n.Contains("voicemeeter")
            || n.Contains("cable") || n.Contains("loopback") || n.Contains("仮想")
            || n.Contains("ngenuity")) return 100;
        if (n.Contains("cam") || n.Contains("camera") || n.Contains("カメラ")) return 10;
        return 0;
    }

    public static List<T> Order<T>(IReadOnlyList<T> devices, Func<T, string> id, Func<T, string> name,
        string? preferredId, string? defaultId, bool preferPhysical)
    {
        var rest = devices.ToList();
        var ordered = new List<T>();
        (bool Found, T Device) Take(string? wanted)
        {
            if (string.IsNullOrWhiteSpace(wanted)) return (false, default!);
            var i = rest.FindIndex(d => string.Equals(id(d), wanted.Trim(), StringComparison.OrdinalIgnoreCase));
            if (i < 0) return (false, default!);
            var d = rest[i];
            rest.RemoveAt(i);
            return (true, d);
        }

        var preferred = Take(preferredId);
        var fallback = Take(defaultId);
        var physical = rest.Where(d => Penalty(name(d)) < 100)
            .OrderBy(d => Penalty(name(d))).ThenBy(d => name(d), StringComparer.OrdinalIgnoreCase).ToList();
        var virtuals = rest.Where(d => Penalty(name(d)) >= 100)
            .OrderBy(d => name(d), StringComparer.OrdinalIgnoreCase).ToList();

        bool IsVirtual(T d) => Penalty(name(d)) >= 100;
        // 名指しが実マイクならそれが先頭。仮想で、実マイク優先なら実マイクの後ろ
        if (preferred.Found && !(preferPhysical && IsVirtual(preferred.Device) && physical.Any(d => Penalty(name(d)) == 0)))
            ordered.Add(preferred.Device);
        else if (preferred.Found)
            virtuals.Insert(0, preferred.Device);
        // Windows の既定が実マイクなら、残りの実マイクより先。仮想なら後ろ
        if (fallback.Found && !IsVirtual(fallback.Device)) ordered.Add(fallback.Device);
        else if (fallback.Found) virtuals.Add(fallback.Device);
        ordered.AddRange(physical);
        ordered.AddRange(virtuals);
        return ordered;
    }
}

/// <summary>
/// 認識器の語ごとの時刻を、音の時刻へ戻す物差し。
///
/// libvosk の Reset() は語ごとの時刻カウンタを0へ戻さない。認識器へ
/// 流した音の総時間の上で時刻が累積し続ける（2026-12-20 実機ログで
/// 確定。800msの区間の聞き直しで合言葉の開始が16秒台に出た）。
/// だから「リセットした所が新しい起点」という置き方は成り立たず、
/// 流した総時間を数えて、起点を「今のチャンクの音の時刻 − 流した
/// 総時間」でチャンクごとに計算し直す。これなら発話の間に流すのを
/// 止めた回も、キューが溢れてチャンクを落とした回も、取得を
/// やり直して音の時刻が0へ戻った回も、同じ式で合う。
///
/// 総時間を0へ戻してよいのは、認識器そのものを作り直したときだけ。
/// 聞き直しの方はこの物差しを持たず、認識器をそのつど作って捨てる
/// （文法つき認識器の作成は実測0〜1msで、数えて引くより確実）。
/// </summary>
public sealed class RecognizerClock(int sampleRate = 16000)
{
    long _fedSamples;
    // 認識器の時刻0に当たる音の時刻。流し続ける限り負へ育つ
    long _epochMs;

    /// <summary>認識器へ流した音の総時間。</summary>
    public long FedMs => _fedSamples * 1000 / sampleRate;

    /// <summary>
    /// チャンクを流す直前に呼ぶ。起点を今のチャンクへ合わせ直してから、
    /// 総時間を進める。順番が逆だと、このチャンクの中の語が1チャンク分ずれる。
    /// </summary>
    public void NoteFeed(long chunkStartMs, int pcmBytes)
    {
        _epochMs = chunkStartMs - FedMs;
        _fedSamples += pcmBytes / 2;
    }

    /// <summary>認識器の秒数（語の start / end）を音の時刻へ。取れていない回（負）は -1。</summary>
    public long ToAudioMs(double recognizerSec) =>
        recognizerSec < 0 ? -1 : _epochMs + (long)Math.Round(recognizerSec * 1000);

    /// <summary>認識器を作り直したときだけ呼ぶ。Reset() の後では絶対に呼ばない。</summary>
    public void ResetForNewRecognizer()
    {
        _fedSamples = 0;
        _epochMs = 0;
    }
}

/// <summary>
/// 続きがくっついた区間から、頭の合言葉だけを救い出す判定。
///
/// 2026-12-20 の実機で割れた形。合言葉だけの区間（460ms）は聞き直しで
/// 0.48〜0.60 で通るのに、「ミューズ、〇〇して」と続きが同じ区間に入った回
/// （1,110〜1,330ms）は、文法の語が1つも出ないまま落ちた。合言葉周辺に
/// 絞った文法で区間全体を1本で読むと、続きの音まで一緒に一番もっともらしい
/// 並びへ寄せられて、静かな声では頭の合言葉ごと [unk] に飲まれる。
/// 正規化のピークも続きの大きい方に合うので、合言葉はさらに小さくなる。
/// 初回だけ通って見えたのは状態が使い切られたからではなく、初回は
/// 合言葉と続きの間に間があって区間が分かれ、合言葉だけの区間として
/// 読めたからだ（04:02 の seg=490ms に対して、落ちた回は seg=1,110ms 以上）。
///
/// 救い方は、区間全体で落ちた回だけ、頭から数百msの窓を長さを振って
/// 聞き直すこと。窓ごとに正規化し直すので合言葉が適正な大きさに戻り、
/// 続きも入らない。劣化させた合成音声の実測では、区間全体で 0.42 ちょうど
/// だった回が頭の窓で 0.69 まで戻った。
///
/// 誤爆の本体は「ミュージック」「ミューズリー」を途中で切ると
/// 「ミューズ」に見えることだ（同じ実測で当て馬30本中、短い窓だけなら
/// 3〜5本が合言葉に見えた）。止め方は2つ。区間全体の読みで頭に当て馬が
/// 見えていた回は救わない（全体を読めば当て馬の方が勝つ回がほとんど）。
/// そして窓1つだけの当たりは数えず、長さの違う窓のうち2つ以上で
/// 同じ合言葉が出た回だけにする。当て馬は短い窓でしか合言葉に見えず、
/// 本物は続きが少し入った窓でも残るので、この2つで実測の誤爆は消えた。
/// </summary>
public static class WakeHeadRescue
{
    /// <summary>区間の頭からの窓の長さ。言い始めのずれと言い方の速さを跨ぐ。</summary>
    public static readonly int[] WindowMs = [550, 700, 850, 1000];

    /// <summary>
    /// これより短い区間は救いにいかない。合言葉だけの区間は全体の読みが
    /// 既に頭の窓と同じで、窓を振っても材料が増えない。
    /// </summary>
    public const int MinSegmentMs = 750;

    public sealed record Hit(long WakeStartMs, long WakeEndMs, double Confidence, int WindowMs);

    /// <summary>
    /// 窓ごとの当たりから発火を決める。decoyAtHead は区間全体の読みで
    /// 頭に当て馬が見えていた回。返すのは採用した当たりで、合言葉の末尾は
    /// 有効な当たりの真ん中を取る（短い窓は末尾を切りがちで、長い窓は
    /// 続きへ寄りがちなので、極端な方を録音の起点にしない）。
    /// 信頼度は一番高い窓の値。
    /// </summary>
    public static Hit? Decide(IEnumerable<Hit?> hits, long segmentFromMs, double need, bool decoyAtHead)
    {
        if (decoyAtHead) return null;
        var valid = hits.OfType<Hit>()
            .Where(h => IsValid(h, segmentFromMs, need))
            .OrderBy(h => h.WakeEndMs)
            .ToList();
        if (valid.Count < 2) return null;
        var middle = valid[valid.Count / 2];
        return middle with { Confidence = valid.Max(h => h.Confidence) };
    }

    /// <summary>窓1つの当たりが数に入るか。判定はここ1か所で、Decide もこれを使う。</summary>
    public static bool IsValid(Hit? hit, long segmentFromMs, double need) =>
        hit is not null
        && hit.Confidence >= need
        && hit.WakeStartMs - segmentFromMs <= SpeechSegmentTracker.WakeAtHeadMs
        && hit.WakeStartMs >= segmentFromMs - 700;

    /// <summary>
    /// 残りの窓を全部読んでも2つに届くか。届かない時点で打ち切ってよい。
    ///
    /// 減らせるのはここまでだ。窓は短い順に読むので、3つ外れた時点で
    /// 残るのは一番長い窓1つだけで、読んでも当たりは最大1つにしか
    /// ならない。動画や会話の声で区間が続く間はこの形がほとんどなので、
    /// 普段の区間では一番重い窓が毎回消える。逆に「2つ当たったら
    /// 打ち切る」はできない。採用する当たりは有効な当たりの真ん中で、
    /// 残りの窓が当たれば真ん中も信頼度も変わるためだ。録音の起点が
    /// 変わるので、判定を変えずに減らす分には入らない。
    /// </summary>
    public static bool StillPossible(int validSoFar, int windowsLeft) =>
        validSoFar + windowsLeft >= 2;
}
