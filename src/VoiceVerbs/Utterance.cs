namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 合言葉のあとの発話を切り取る分。音の取り方（WASAPI）にも認識器にも
/// 依存させず、チャンクの列と水準だけを受けて「合言葉だけか、続きが
/// あるか」「言い終わったか」を決める。ここを純粋に保つと、マイクと部屋の
/// 音が無い手元でも、間の取り方を振った合成の列で判定を確かめられる。
///
/// 時刻は全部、音の時刻（サンプル数から数えたミリ秒）で持つ。壁時計で
/// 持つと、認識が数百ミリ秒遅れた回に無音の長さがその分だけ狂う。
/// 認識器は合言葉の末尾を音の時刻で返してくれる（Vosk の語ごとの end）
/// ので、続きの始まりも同じ物差しで置ける。
/// </summary>
public sealed record AudioChunk(byte[] Pcm, long StartMs, int DurationMs, double Rms, double Peak,
    // 処理前の生音。聞き直しが区間を整え直すために持つ（メモリの中だけ）
    byte[]? RawPcm = null)
{
    public long EndMs => StartMs + DurationMs;
}

/// <summary>
/// 直近の音を持つリングバッファ。合言葉の検出は、部分結果の居座り
/// （150ms）か、末尾の無音判定を経ているので、検出した時点では
/// 「ミューズ、」の次がもう始まっていることがある。検出から録り始める
/// 作りだと頭が欠けるので、常時聞き取りの間はずっと直近3秒ほどを
/// 保持し、検出したらそこから録音を組み立てる。
///
/// 保持はメモリの中だけで、古い分は押し出される。ファイルにもログにも
/// 出さない。聞き流した音を後から辿れる形では何も残さない、という
/// 合言葉側の約束はここでも変えない。
/// </summary>
public sealed class AudioRing(int keepMs = 3000)
{
    readonly List<AudioChunk> _chunks = new();
    readonly int _keepMs = Math.Clamp(keepMs, 500, 10000);

    public IReadOnlyList<AudioChunk> Chunks => _chunks;


    public long OldestMs => _chunks.Count > 0 ? _chunks[0].StartMs : 0;
    public long NewestMs => _chunks.Count > 0 ? _chunks[^1].EndMs : 0;

    public void Add(AudioChunk chunk)
    {
        _chunks.Add(chunk);
        var floor = chunk.EndMs - _keepMs;
        var drop = 0;
        while (drop < _chunks.Count - 1 && _chunks[drop].EndMs <= floor) drop++;
        if (drop > 0) _chunks.RemoveRange(0, drop);
    }

    public void Clear() => _chunks.Clear();
}

/// <summary>
/// 声と無音の切り分け。音量のしきい値1つにはしない。
///
/// 水準は増幅前の生の値で見る（増幅後の PCM で切ると、無音時に16倍まで
/// 持ち上がった部屋のノイズを声と読む）。しきい値は直近のノイズフロア
/// からの相対値で、絶対値の下限も置く。静かな部屋ではフロアがほぼ0に
/// なるので、相対値だけだとキーボードの1打でも声になる。
///
/// フロアは「下がるのは速く、上がるのはゆっくり」で追う。声が続いている
/// 間にフロアが声まで上がってしまうと、言い終わりが見えなくなる。
/// </summary>
public sealed class VoiceActivity
{
    public double Floor { get; private set; } = 0.0004;

    /// <summary>フロアの何倍で声とみなすか。</summary>
    public double Ratio { get; init; } = 3.0;
    /// <summary>
    /// 絶対値の下限（RMS）。実機の部屋のノイズは RMS 0.0002 前後で、
    /// 目の前の声のピークが 0.01〜0.07。ベッドから離れた声の RMS は
    /// その数分の一になるので、下限は 0.0005 まで下げて、実質は
    /// 「部屋のノイズの3倍」という相対値で決まる形にしてある。
    /// 下限を残すのは、ノイズがほぼ0の環境で物音を声と読まないため。
    /// </summary>
    public double AbsoluteMin { get; init; } = 0.0005;
    /// <summary>声の途切れ（促音・子音）を無音の始まりにしない時間。</summary>
    public int HangoverMs { get; init; } = 150;

    long _voicedUntilMs = long.MinValue / 4;

    public double Threshold => Math.Max(Floor * Ratio, AbsoluteMin);

    /// <summary>フロアの学習だけ進める（判定はしない）。常時聞き取りの間はこちら。</summary>
    public void Learn(double rms)
    {
        if (rms <= 0) return;
        // 下がるのは速く（静かになったらすぐ感度を戻す）、上がるのは
        // 1チャンクで2%まで。声や音楽が鳴っていてもフロアは声に追いつかない
        Floor = rms < Floor
            ? Floor * 0.7 + rms * 0.3
            : Floor * 0.98 + rms * 0.02;
        Floor = Math.Clamp(Floor, 0.00005, 0.02);
    }

    /// <summary>このチャンクが声かどうか。ハングオーバー込み。</summary>
    public bool IsVoiced(AudioChunk chunk)
    {
        if (chunk.Rms >= Threshold)
        {
            _voicedUntilMs = Math.Max(_voicedUntilMs, chunk.EndMs + HangoverMs);
            return true;
        }
        Learn(chunk.Rms);
        return chunk.StartMs < _voicedUntilMs;
    }

    /// <summary>ハングオーバー抜きの素の判定。発話の長さを数えるのはこちら。</summary>
    public bool IsLoud(AudioChunk chunk) => chunk.Rms >= Threshold;

    public void ResetHangover() => _voicedUntilMs = long.MinValue / 4;
}

public enum UtteranceState
{
    /// <summary>まだ続きがあるかどうか分からない。</summary>
    Waiting,
    /// <summary>合言葉だけだった。通話へ行く。</summary>
    WakeOnly,
    /// <summary>続きを録っている最中。</summary>
    Recording,
    /// <summary>言い終わった（または上限）。</summary>
    Done,
}

/// <summary>
/// 合言葉の検出から、通話か命令かの分岐と、言い終わりまでを持つ。
///
/// 分岐の決め方は「合言葉の末尾から一定の間に、声らしい音がまとまって
/// 来たか」だ。1チャンクの物音で通話を取り消さないよう、声の合計が
/// 少し溜まるまでは決めない。逆に、続きが始まっているのに通話へ行って
/// しまうのが一番まずいので、待つ時間は短く、決めるのに要る声も短く
/// してある。既定は1.5秒で、「ミューズ」と言ってから少し考えて
/// 言い出す形も命令になる（2026-12-19 本人「ちょい早いかな。もっと
/// 余裕欲しい」）。合言葉だけの通話はその分遅くなるが、拾えた合図を
/// 先に出すので無言で待たされる形にはならない。設定で変えられる。
///
/// 言い終わりは EndpointingConfig の可変式で、無音の間も語尾を見直して
/// 締切を伸ばす。一度伸ばした締切は短くしない。Vosk の途中結果は無音の
/// 開始時点では語尾まで届いていないことがあり、あとから「けど」が
/// 出てくるためだ（2026-12-19 の実測でも、間1.5秒の文では無音の開始
/// 時点の語尾がまだ「は」だった）。
/// </summary>
public sealed class UtteranceTracker
{
    readonly EndpointingConfig _config;
    readonly VoiceActivity _vad;
    readonly List<AudioChunk> _chunks = new();

    public UtteranceTracker(
        EndpointingConfig config,
        VoiceActivity vad,
        long wakeEndMs,
        IEnumerable<AudioChunk> ring,
        int continuationWaitMs = 1500,
        int continuationSpeechMs = 180,
        int prerollMs = 350)
    {
        _config = config;
        _vad = vad;
        WakeEndMs = wakeEndMs;
        ContinuationWaitMs = Math.Clamp(continuationWaitMs, 200, 4000);
        ContinuationSpeechMs = Math.Clamp(continuationSpeechMs, 40, 1000);
        PrerollMs = Math.Clamp(prerollMs, 0, 1500);
        // 録音の頭は合言葉の末尾の少し前。末尾の推定が少し後ろへずれても
        // 続きの頭を切らないための余裕で、合言葉の尻尾が少し入る分は
        // 文字側で先頭の合言葉を落とす
        RecordFromMs = wakeEndMs - PrerollMs;
        foreach (var c in ring)
            if (c.EndMs > RecordFromMs) _chunks.Add(c);
        // リングの中の分も、続きと無音の判定に数える。検出の時点で
        // 続きが始まっている回は、ここで既に決まる
        foreach (var c in _chunks) Observe(c);
    }

    public long WakeEndMs { get; }
    public long RecordFromMs { get; }
    public int ContinuationWaitMs { get; }
    public int ContinuationSpeechMs { get; }
    public int PrerollMs { get; }

    public UtteranceState State { get; private set; } = UtteranceState.Waiting;
    /// <summary>合言葉の末尾より後の、声の合計（無音を除く）。</summary>
    public long SpeechMs { get; private set; }
    /// <summary>合言葉の末尾の直後、続きとして数えない時間。</summary>
    public const int WakeTailGuardMs = 150;

    /// <summary>
    /// 送る価値のある発話か。声が短すぎる回は、誤検出に物音が重なった
    /// ものがほとんどで、公式側は雑音でも何か文字にしてしまう。
    /// 「次」のような短い命令でも声は300ms前後ある。
    /// </summary>
    public bool WorthSending => SpeechMs >= 300;
    public long? FirstSpeechMs { get; private set; }
    public long LastSpeechEndMs { get; private set; }
    public long NowMs { get; private set; }
    public string TailText { get; private set; } = "";
    public EndpointWait? LastWait { get; private set; }
    public bool HitMaxUtterance { get; private set; }
    /// <summary>無音の締切（音の時刻）。語尾で伸びることはあっても縮まない。</summary>
    public long DeadlineMs { get; private set; }

    public IReadOnlyList<AudioChunk> Chunks => _chunks;

    /// <summary>反応音が鳴っている区間の終わり（音の時刻）。</summary>
    long _chimeUntilMs;

    /// <summary>
    /// 「拾えた」の反応音を鳴らした区間を、声の判定から外す。スピーカーから
    /// 回り込んだ音を続きと読むと、合言葉だけの通話が雑音の命令になる。
    /// 録音そのものは捨てない。音に被せて言い出した回でも、声は PCM に
    /// 残り、区間を過ぎた分で続きとして決まる。
    /// </summary>
    public void NoteChime(long fromMs, int durationMs = 350) =>
        _chimeUntilMs = Math.Max(_chimeUntilMs, fromMs + durationMs);

    /// <summary>
    /// 続きがまだ無く、反応音を出してよい頃合いか。合言葉の末尾から
    /// 500ms 静かなままなら、言い出しに被る心配より「拾えたのか」が
    /// 分からないまま待たされる方が大きい。
    /// </summary>
    public bool ReadyForPickedChime =>
        State == UtteranceState.Waiting && SpeechMs == 0 && _chimeUntilMs == 0
        && NowMs - WakeEndMs >= 500;


    /// <summary>語尾の途中結果を渡す。無音の間も呼んでよい。</summary>
    public void NoteTail(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        TailText = text;
        RefreshDeadline();
    }

    public UtteranceState Add(AudioChunk chunk)
    {
        if (State is UtteranceState.Done or UtteranceState.WakeOnly) return State;
        _chunks.Add(chunk);
        Observe(chunk);
        return State;
    }

    void Observe(AudioChunk chunk)
    {
        NowMs = Math.Max(NowMs, chunk.EndMs);
        // 合言葉そのものの音は続きに数えない。末尾の推定は100ms前後
        // ずれるので、末尾の直後150msも数えない。ここを数えると、
        // 合言葉の尻尾だけで「続きがある」ことになって通話が消える
        // （2026-12-19 実機。誤検出の回に firstMs=0 speechMs=200 で
        // 命令になり、雑音が「It's.」として送信された）。
        // 本当の続きはこの後も続くので、数えるのが150ms遅れるだけだ
        var from = Math.Max(chunk.StartMs, WakeEndMs + WakeTailGuardMs);
        from = Math.Max(from, _chimeUntilMs);
        if (chunk.EndMs > from && _vad.IsLoud(chunk))
        {
            FirstSpeechMs ??= from;
            SpeechMs += chunk.EndMs - from;
            LastSpeechEndMs = Math.Max(LastSpeechEndMs, chunk.EndMs);
        }
        Decide();
    }

    void Decide()
    {
        if (State is UtteranceState.Done or UtteranceState.WakeOnly) return;

        if (State == UtteranceState.Waiting)
        {
            if (SpeechMs >= ContinuationSpeechMs)
            {
                State = UtteranceState.Recording;
                RefreshDeadline();
            }
            else if (NowMs - WakeEndMs >= ContinuationWaitMs
                     && NowMs - LastSpeechEndMs >= 200)
            {
                // 待ち時間を過ぎても声が溜まらず、今も鳴っていない。
                // 物音が1つあっただけの回もここへ来る
                State = UtteranceState.WakeOnly;
                return;
            }
            else return;
        }

        if (State != UtteranceState.Recording) return;
        RefreshDeadline();

        var maxMs = Math.Clamp(_config.MaxUtteranceSec, 5, 600) * 1000L;
        if (NowMs - WakeEndMs >= maxMs)
        {
            HitMaxUtterance = true;
            State = UtteranceState.Done;
            return;
        }
        // 無音は最後の声から数える。ハングオーバーは締切の側に入れてある
        if (NowMs >= DeadlineMs)
            State = WorthSending ? UtteranceState.Done : UtteranceState.WakeOnly;
    }

    void RefreshDeadline()
    {
        if (State != UtteranceState.Recording) return;
        var wait = _config.WaitMs(SpeechMs / 1000.0, TailText);
        LastWait = wait;
        var deadline = LastSpeechEndMs + Math.Clamp(_config.VadHangoverMs, 0, 600) + wait.Ms;
        // 声が増えれば締切は自然に後ろへ動く。語尾の見直しで短くなる
        // 方向には動かさない（あとから出た語尾で切るのが一番困る）
        DeadlineMs = Math.Max(DeadlineMs, deadline);
        if (NowMs >= DeadlineMs && SpeechMs >= ContinuationSpeechMs)
        {
            // NoteTail から来た場合も、締切を過ぎていればここで畳む
            // （次のチャンクを待つと50ms遅れるだけだが、音が止まった
            // 環境では次のチャンク自体が来ない）
            if (NowMs - LastSpeechEndMs > wait.Ms)
                State = WorthSending ? UtteranceState.Done : UtteranceState.WakeOnly;
        }
    }

    /// <summary>
    /// 流し込む PCM。末尾の無音は少し残して落とす。無音をそのまま
    /// 流すと、その分だけ文字化の開始が遅れる。ただし切りすぎると
    /// 語尾の子音を落とすので、最後の声から250msは残す。
    /// </summary>
    public byte[] BuildPcm(int sampleRate = 16000, int tailKeepMs = 250)
    {
        var until = LastSpeechEndMs > 0 ? LastSpeechEndMs + tailKeepMs : NowMs;
        using var stream = new MemoryStream();
        foreach (var c in _chunks)
        {
            if (c.StartMs >= until) break;
            var skipMs = Math.Max(0, RecordFromMs - c.StartMs);
            var takeMs = Math.Min(c.EndMs, until) - c.StartMs - skipMs;
            if (takeMs <= 0) continue;
            var bytesPerMs = sampleRate * 2 / 1000.0;
            var start = (int)Math.Min(c.Pcm.Length, Math.Round(skipMs * bytesPerMs) / 2 * 2);
            var count = (int)Math.Min(c.Pcm.Length - start, Math.Round(takeMs * bytesPerMs) / 2 * 2);
            if (count > 0) stream.Write(c.Pcm, start, count);
        }
        return stream.ToArray();
    }

    /// <summary>ログ用の1行。発話の文字は入れない。</summary>
    public string Describe() =>
        $"state={State} speechMs={SpeechMs} firstMs={(FirstSpeechMs is { } f ? f - WakeEndMs : -1)} "
        + $"spanMs={NowMs - WakeEndMs} tail={LastWait?.TailKind ?? "none"} "
        + $"waitMs={LastWait?.Ms ?? 0} band={LastWait?.Band ?? "-"} max={HitMaxUtterance}";
}

/// <summary>
/// ピッチを保ったまま速くする（WSOLA）。
///
/// 公式の音声入力は、流し込んだ音の長さぶんだけ待たされる。再生速度を
/// 上げるだけだとピッチも上がって2倍で既に崩れたが、ピッチ保持なら
/// 2倍でも2.5倍でも正しく読めた（2026-12-19 実測、ffmpeg の atempo）。
/// アプリに ffmpeg は無いので、同じ考え方の時間伸縮をここに持つ。
///
/// 窓を重ねて足すときに、前の窓と波形が一番合う位置を少し探してから
/// 重ねるのが WSOLA で、探さない素の OLA より声の周期が壊れにくい。
/// 16kHz の数十秒なら計算は一瞬で済む。
/// </summary>
public static class TimeStretch
{
    public static byte[] Speed(byte[] pcm16, double factor, int sampleRate = 16000)
    {
        factor = Math.Clamp(factor, 0.5, 3.0);
        if (Math.Abs(factor - 1) < 0.01 || pcm16.Length < sampleRate) return pcm16;

        var input = new float[pcm16.Length / 2];
        for (var i = 0; i < input.Length; i++)
            input[i] = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768f;

        var window = Math.Max(128, sampleRate / 40);        // 25ms
        var hop = window / 2;
        var search = window / 2;
        var weights = new float[window];
        for (var i = 0; i < window; i++)
            weights[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (window - 1)));

        var outLen = (int)(input.Length / factor) + window;
        var output = new float[outLen];
        var norm = new float[outLen];

        var outPos = 0;
        double inPos = 0;
        while (outPos + window < outLen && inPos + window < input.Length)
        {
            var ideal = (int)Math.Round(inPos);
            var best = ideal;
            if (outPos > 0)
            {
                // 重なる区間で、既に置いた音と一番合う位置を探す。
                // 出力側は窓の重みで割って素の波形に戻してから比べる
                var bestScore = double.MinValue;
                var overlap = Math.Min(hop, window);
                for (var d = -search; d <= search; d += 4)
                {
                    var start = ideal + d;
                    if (start < 0 || start + window >= input.Length) continue;
                    double score = 0;
                    for (var i = 0; i < overlap; i += 2)
                    {
                        var n = norm[outPos + i];
                        if (n <= 0.001) continue;
                        score += input[start + i] * (output[outPos + i] / n);
                    }
                    if (score > bestScore) { bestScore = score; best = start; }
                }
            }
            for (var i = 0; i < window; i++)
            {
                output[outPos + i] += input[best + i] * weights[i];
                norm[outPos + i] += weights[i];
            }
            outPos += hop;
            inPos += hop * factor;
        }

        var end = Math.Min(outLen, outPos + window);
        var bytes = new byte[end * 2];
        for (var i = 0; i < end; i++)
        {
            var v = norm[i] > 0.001 ? output[i] / norm[i] : 0;
            var s = (short)Math.Clamp(Math.Round(v * 32767), -32768, 32767);
            bytes[i * 2] = (byte)(s & 0xFF);
            bytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return bytes;
    }

    /// <summary>
    /// 発話の長さで倍率を決める。短い命令は速くしても得が小さく、
    /// 崩れる危険だけが増える。長い発話ほど速くする値打ちがある。
    /// 上限は実測で崩れなかった2倍に置く（2.5倍も読めたが、合成音声は
    /// 雑音ゼロで本人の声より条件がいい。余裕を残す）。
    /// </summary>
    public static double FactorFor(double seconds, double max = 2.0) =>
        seconds < 2.5 ? 1.0
        : seconds < 5 ? Math.Min(1.5, max)
        : seconds < 10 ? Math.Min(1.75, max)
        : max;

    public static byte[] Wav(byte[] pcm16, int sampleRate = 16000)
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write("RIFF"u8);
        w.Write(36 + pcm16.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);              // PCM
        w.Write((short)1);              // mono
        w.Write(sampleRate);
        w.Write(sampleRate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(pcm16.Length);
        w.Write(pcm16);
        w.Flush();
        return s.ToArray();
    }
}

/// <summary>
/// 文字化された発話の先頭から合言葉を落とす。
///
/// 録音の頭には余裕を持たせてあるので、合言葉の全部か尻尾が入ることが
/// ある。「ミューズ、音楽を止めて」をそのまま送っても意味は通るが、
/// 毎回呼びかけが付いた記録になるし、即応の判定でも邪魔になる。
///
/// 落とすのは先頭だけだ。文の中の「ミューズ」は本人の言葉なので触らない。
/// 合言葉しか無かった回は空を返す（呼び側は送らない）。
/// </summary>
public static class WakeText
{
    static readonly string[] Forms =
    [
        "ミューズ", "みゅーず", "ミユーズ", "ミュース", "ミューズー", "ミューズッ",
        "ミューズさん", "Muse", "muse", "MUSE", "ミュー", "ューズ", "ーズ",
    ];

    // 公式側が合言葉を聞き違えた形。2026-12-19 の実機で「ミューズ」が
    // 「ニュース、」になった。録音の頭には合言葉の尻尾が入っているので
    // 先頭の語は合言葉そのもののはずだが、命令が本当にこの語で始まる回も
    // あるため、区切りが後ろに付いているときだけ落とす
    static readonly string[] Misheard = ["ニュース", "ミュース", "ニユーズ", "ヒューズ", "ミューズ"];

    public static string Strip(string? text)
    {
        var t = (text ?? "").Trim();
        // 先頭の句読点や記号を先に落とす（「、ミューズ」や「…」で始まる回）
        t = t.TrimStart('、', '。', ',', '.', '…', '・', ' ', '　', '「', '『', '"', '\'');
        foreach (var form in Forms.OrderByDescending(f => f.Length))
        {
            if (!t.StartsWith(form, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = t[form.Length..];
            // 「ミュージック」の頭を「ミュー」で落とさない。合言葉の直後が
            // カタカナで続いているなら、別の語の一部として触らない
            if (rest.Length > 0 && form.Length <= 3
                && rest[0] is >= 'ァ' and <= 'ヶ') continue;
            t = rest.TrimStart('、', '。', ',', '.', '…', '・', ' ', '　', '！', '!', '？', '?', 'ー', 'ッ');
            return t.Trim();
        }
        foreach (var form in Misheard)
        {
            if (!t.StartsWith(form, StringComparison.Ordinal)) continue;
            var rest = t[form.Length..];
            if (rest.Length == 0 || !"、。,. …　！!？?".Contains(rest[0])) continue;
            t = rest.TrimStart('、', '。', ',', '.', '…', '・', ' ', '　', '！', '!', '？', '?');
            break;
        }
        return t.Trim();
    }
}

/// <summary>
/// 録り終わった発話の水準を、公式が聞き取りやすい大きさへ整える。
///
/// ベッドから離れて話す声は、目の前の声よりずっと小さい（実機で目の前は
/// 生ピーク 0.01〜0.07、部屋のノイズは RMS 0.0002 前後）。常時聞き取りの
/// 自動増幅はチャンクごとの包絡で動くので、言い始めと途中で増幅が変わり、
/// 発話全体としては水準が揃わない。録り終わってから全体を見て1つの
/// 倍率で持ち上げる方が、声の抑揚を壊さずに済む。
///
/// ノイズまで一緒に持ち上げないために、静かな区間は先に沈める。
/// 20ms ごとの RMS から、静かな側（下位10%）を部屋のノイズ、声の側を
/// 発話の水準として読み、ノイズに近い区間へは滑らかに減衰を掛ける。
/// 硬いゲートにしないのは、語尾の小さい子音を切り落とすためだ。
/// </summary>
public static class AudioNormalize
{
    public sealed record Result(byte[] Pcm, double Gain, double PeakBefore, double PeakAfter, double NoiseRms);

    public static Result Apply(byte[] pcm16, int sampleRate = 16000, double targetPeak = 0.72)
    {
        var n = pcm16.Length / 2;
        if (n < sampleRate / 50) return new Result(pcm16, 1, 0, 0, 0);
        var x = new double[n];
        var peak = 0.0;
        for (var i = 0; i < n; i++)
        {
            x[i] = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768.0;
            peak = Math.Max(peak, Math.Abs(x[i]));
        }
        if (peak <= 0) return new Result(pcm16, 1, 0, 0, 0);

        // 20ms の枠ごとの RMS。静かな側が部屋、大きい側が声
        var frame = Math.Max(1, sampleRate / 50);
        var frames = (n + frame - 1) / frame;
        var rms = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            double sum = 0; var count = 0;
            for (var i = f * frame; i < Math.Min(n, (f + 1) * frame); i++, count++)
                sum += x[i] * x[i];
            rms[f] = Math.Sqrt(sum / Math.Max(1, count));
        }
        var sorted = rms.OrderBy(v => v).ToArray();
        var noise = sorted[Math.Min(sorted.Length - 1, sorted.Length / 10)];
        var voice = sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.9))];
        // ゲートの境目。ノイズの2.5倍と、声の8% のうち小さい方。
        // 声がノイズに近い回に境目を声の上へ置くと、発話ごと沈む
        var gate = Math.Min(Math.Max(noise * 2.5, 1e-5), Math.Max(voice * 0.35, 1e-5));

        var gain = Math.Clamp(targetPeak / peak, 0.5, 48.0);
        // 枠ごとの倍率を滑らかにする。枠の境目で段差が出るとプチッと鳴る
        var scale = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            var r = rms[f];
            // ゲート以下は0.18倍、ゲートの2.2倍以上は等倍、その間は滑らかに
            var t = Math.Clamp((r - gate) / Math.Max(gate * 1.2, 1e-6), 0, 1);
            scale[f] = 0.18 + 0.82 * (t * t * (3 - 2 * t));
        }
        for (var pass = 0; pass < 2; pass++)
        {
            var prev = (double[])scale.Clone();
            for (var f = 0; f < frames; f++)
            {
                var a = prev[Math.Max(0, f - 1)];
                var b = prev[Math.Min(frames - 1, f + 1)];
                // 声の枠は沈めない方向にだけ均す（頭の子音を守る）
                scale[f] = prev[f] > 0.9 ? prev[f]
                    : Math.Max(prev[f] * 0.6 + (a + b) * 0.2, prev[f] * 0.85);
            }
        }

        var outPcm = new byte[n * 2];
        var peakAfter = 0.0;
        for (var i = 0; i < n; i++)
        {
            var f = Math.Min(frames - 1, i / frame);
            var next = Math.Min(frames - 1, f + 1);
            var frac = (i % frame) / (double)frame;
            var s = scale[f] * (1 - frac) + scale[next] * frac;
            var v = x[i] * gain * s;
            // 念のための柔らかい天井。ピークで合わせているので通常は当たらない
            v = Math.Clamp(v, -0.98, 0.98);
            peakAfter = Math.Max(peakAfter, Math.Abs(v));
            var o = (short)Math.Round(v * 32767);
            outPcm[i * 2] = (byte)(o & 0xFF);
            outPcm[i * 2 + 1] = (byte)((o >> 8) & 0xFF);
        }
        return new Result(outPcm, gain, peak, peakAfter, noise);
    }
}
