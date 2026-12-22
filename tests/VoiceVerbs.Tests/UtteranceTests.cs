using WakeMuse.VoiceVerbs;

// 合言葉のあとの発話の切り取り。マイクと部屋の音は無いので、間の取り方を
// 振った合成のチャンク列で見る。ここで分かるのは判定の形だけで、VAD の
// しきい値が本人の声と部屋に合っているかどうかは実機でしか分からない。
static class UtteranceTests
{
    const int Chunk = 50;
    const double VoiceRms = 0.008;
    const double QuietRms = 0.0003;

    static AudioChunk C(long start, bool voice, double? rms = null) =>
        new(new byte[1600], start, Chunk, rms ?? (voice ? VoiceRms : QuietRms),
            voice ? 0.03 : 0.001);

    /// <summary>(声か, ミリ秒) の並びからチャンク列を作る。</summary>
    static List<AudioChunk> Seq(long from, params (bool Voice, int Ms)[] spans)
    {
        var list = new List<AudioChunk>();
        var t = from;
        foreach (var (voice, ms) in spans)
            for (var i = 0; i < ms / Chunk; i++, t += Chunk) list.Add(C(t, voice));
        return list;
    }

    static UtteranceTracker Track(
        IEnumerable<AudioChunk> after, long wakeEnd = 10000, string tail = "",
        IEnumerable<AudioChunk>? ring = null, EndpointingConfig? config = null)
    {
        var vad = new VoiceActivity();
        for (var i = 0; i < 200; i++) vad.Learn(QuietRms);
        var tracker = new UtteranceTracker(
            config ?? EndpointingConfig.Defaults, vad, wakeEnd, ring ?? []);
        foreach (var c in after)
        {
            if (tail.Length > 0) tracker.NoteTail(tail);
            if (tracker.Add(c) is UtteranceState.Done or UtteranceState.WakeOnly) break;
        }
        return tracker;
    }

    public static Task WakeOnlyGoesToCall()
    {
        // 合言葉だけ。待つ時間が過ぎたら通話へ
        var t = Track(Seq(10000, (false, 3000)));
        Check.Equal(UtteranceState.WakeOnly, t.State, "合言葉だけ");
        Check.That(t.NowMs - 10000 is >= 1500 and <= 1600,
            $"続きを待つ時間が既定の1.5秒でない: {t.NowMs - 10000}ms");

        // 物音が1つ（50ms）だけでも通話を取り消さない
        var noise = Track(Seq(10000, (false, 300), (true, 50), (false, 3000)));
        Check.Equal(UtteranceState.WakeOnly, noise.State, "物音1つで命令になった");

        // 合言葉の尻尾が末尾の推定より後ろへ残った回。2026-12-19 の実機で
        // firstMs=0 speechMs=200 の雑音が命令として送信された形
        var tail = Track(Seq(10000, (true, 200), (false, 3000)));
        Check.Equal(UtteranceState.WakeOnly, tail.State, "合言葉の尻尾で命令になった");

        // 声が短すぎる回も送らない（誤検出に物音が重なったもの）
        var blip = Track(Seq(10000, (false, 200), (true, 200), (false, 3000)));
        Check.Equal(UtteranceState.WakeOnly, blip.State, "短すぎる声を送った");

        // 1.2秒空けてから言い出す形は命令（2026-12-19 本人「もっと余裕欲しい」）
        var leisurely = Track(Seq(10000, (false, 1200), (true, 1500), (false, 4000)));
        Check.Equal(UtteranceState.Done, leisurely.State, "間を置いた言い出し");

        // 猶予を過ぎてから言い出す形は通話。通話の中で言えば済む
        var late = Track(Seq(10000, (false, 1900), (true, 2000), (false, 3000)));
        Check.Equal(UtteranceState.WakeOnly, late.State, "遅い言い出し");

        // 「拾えた」の反応音。静かなまま500msで出してよく、回り込んだ音は
        // 続きに数えない。音に被せて言い出しても、区間を過ぎた分で決まる
        var vad = new VoiceActivity();
        for (var i = 0; i < 200; i++) vad.Learn(QuietRms);
        var chimed = new UtteranceTracker(EndpointingConfig.Defaults, vad, 10000, []);
        foreach (var c in Seq(10000, (false, 500))) chimed.Add(c);
        Check.That(chimed.ReadyForPickedChime, "静かなまま500msで反応音の合図が出ない");
        chimed.NoteChime(chimed.NowMs);
        Check.That(!chimed.ReadyForPickedChime, "反応音の合図が二度出る");
        foreach (var c in Seq(10500, (true, 350), (false, 3000)))
            if (chimed.Add(c) is UtteranceState.Done or UtteranceState.WakeOnly) break;
        Check.Equal(UtteranceState.WakeOnly, chimed.State, "反応音を続きと読んだ");

        var vad2 = new VoiceActivity();
        for (var i = 0; i < 200; i++) vad2.Learn(QuietRms);
        var over = new UtteranceTracker(EndpointingConfig.Defaults, vad2, 10000, []);
        foreach (var c in Seq(10000, (false, 500))) over.Add(c);
        over.NoteChime(over.NowMs);
        foreach (var c in Seq(10500, (true, 1800), (false, 4000)))
            if (over.Add(c) is UtteranceState.Done or UtteranceState.WakeOnly) break;
        Check.Equal(UtteranceState.Done, over.State, "反応音に被せた言い出しを落とした");
        Check.That(over.BuildPcm().Length > 0, "反応音の区間の録音まで捨てた");
        return Task.CompletedTask;
    }

    public static Task ShortCommandIsQuick()
    {
        // 「ミューズ、音楽を止めて」 相当。間150ms、声1.2秒
        var t = Track(Seq(10000, (false, 150), (true, 1200), (false, 4000)),
            tail: "音楽 を 止め て");
        Check.Equal(UtteranceState.Done, t.State, "短い命令");
        var silence = t.NowMs - t.LastSpeechEndMs;
        Check.That(silence is >= 600 and <= 900,
            $"短い命令の無音待ちが {silence}ms（可変式は600ms+ハングオーバー）");
        Check.Equal("short", t.LastWait!.Band, "帯");
        return Task.CompletedTask;
    }

    public static Task ContinuationTailHoldsLonger()
    {
        // 「さっきの動画の字幕なんだけど」+間1.8秒+続き。固定1.2秒なら切れる
        var t = Track(
            Seq(10000, (false, 150), (true, 3300), (false, 1800), (true, 2000), (false, 5000)),
            tail: "さっき の 動画 の 字幕 な ん だ けど");
        Check.Equal(UtteranceState.Done, t.State, "けど");
        Check.That(t.SpeechMs > 5000, $"間のあとの続きを落とした: {t.Describe()}");

        // 同じ間でも言い切りなら、そこで切れる（全部長く待つのでは意味が無い）
        var done = Track(
            Seq(10000, (false, 150), (true, 3300), (false, 1800), (true, 2000), (false, 5000)),
            tail: "さっき の 動画 の 字幕 を 直して ください");
        Check.That(done.SpeechMs < 4000, $"言い切りでも長く待った: {done.Describe()}");

        // 語尾が取れなければ長さだけの判定に落ちる
        var noTail = Track(Seq(10000, (false, 150), (true, 9000), (false, 5000)));
        Check.Equal("long", noTail.LastWait!.Band, "長い発話");
        Check.Equal(1200, noTail.LastWait.Ms, "語尾なしの待ち");
        return Task.CompletedTask;
    }

    public static Task LateTailExtendsDeadline()
    {
        // 無音の開始時点では語尾がまだ「は」で、あとから「けど」が出る形。
        // 2026-12-19 の Vosk 実測で実際に起きた遅れ
        var vad = new VoiceActivity();
        for (var i = 0; i < 200; i++) vad.Learn(QuietRms);
        var t = new UtteranceTracker(EndpointingConfig.Defaults, vad, 10000, []);
        foreach (var c in Seq(10000, (false, 150), (true, 3300))) t.Add(c);
        t.NoteTail("さっき の 動画 は");
        var first = t.DeadlineMs;
        foreach (var c in Seq(13450, (false, 600))) t.Add(c);
        Check.Equal(UtteranceState.Recording, t.State, "まだ録っているはず");
        t.NoteTail("さっき の 動画 の 字幕 な ん だ けど");
        Check.That(t.DeadlineMs >= first, "締切が縮んだ");
        // 言い切りに化けても、一度伸ばした締切は短くしない
        t.NoteTail("ください");
        Check.That(t.DeadlineMs >= first, "締切が後から縮んだ");
        return Task.CompletedTask;
    }

    public static Task RingKeepsTheHead()
    {
        // 検出は合言葉の末尾より600ms遅れて来た。その間の続きはリングにある
        var ring = new AudioRing(3000);
        foreach (var c in Seq(6000, (false, 3000), (true, 600), (false, 150), (true, 450)))
            ring.Add(c);
        Check.That(ring.OldestMs >= 7200 && ring.NewestMs - ring.OldestMs <= 3050,
            $"リングが古い分を持ちすぎ: {ring.OldestMs}〜{ring.NewestMs}");

        // 合言葉は9000〜9600、続きは9750から。検出は10200
        var t = Track(Seq(10200, (true, 1000), (false, 4000)),
            wakeEnd: 9600, ring: ring.Chunks);
        Check.Equal(UtteranceState.Done, t.State, "リングからの続き");
        Check.That(t.FirstSpeechMs is <= 9800,
            $"続きの頭を落とした: first={t.FirstSpeechMs}");
        var pcm = t.BuildPcm();
        // 9600-350 の余裕から、最後の声+250msまで。末尾の無音4秒は入らない
        var seconds = pcm.Length / 32000.0;
        Check.That(seconds is > 1.5 and < 2.6, $"流し込む長さが {seconds:0.00}秒");
        return Task.CompletedTask;
    }

    public static Task VadFollowsTheRoom()
    {
        var vad = new VoiceActivity();
        for (var i = 0; i < 400; i++) vad.Learn(0.0003);
        Check.That(vad.IsLoud(C(0, true, 0.004)), "静かな部屋で小さい声を落とした");
        Check.That(!vad.IsLoud(C(0, false, 0.0006)), "部屋のノイズを声と読んだ");

        // うるさい部屋（扇風機や PC のファン）ではフロアが上がって感度が落ちる
        var loud = new VoiceActivity();
        for (var i = 0; i < 4000; i++) loud.Learn(0.002);
        Check.That(!loud.IsLoud(C(0, false, 0.003)), "うるさい部屋のノイズを声と読んだ");
        Check.That(loud.IsLoud(C(0, true, 0.02)), "うるさい部屋で声を落とした");

        // 声が続いてもフロアは声に追いつかない（言い終わりが見えなくなる）
        var v = new VoiceActivity();
        for (var i = 0; i < 400; i++) v.Learn(0.0003);
        for (var i = 0; i < 600; i++) v.IsVoiced(C(i * 50, true, 0.01));   // 30秒の声
        Check.That(v.Threshold < 0.01, $"フロアが声まで上がった: {v.Threshold:0.0000}");
        return Task.CompletedTask;
    }

    public static Task StretchKeepsPitchAndLevel()
    {
        // 150Hz の声らしい音を4秒。2倍で2秒前後になり、周期は変わらない
        const int rate = 16000;
        var pcm = new byte[rate * 4 * 2];
        for (var i = 0; i < rate * 4; i++)
        {
            var env = 0.6 + 0.4 * Math.Sin(2 * Math.PI * 3 * i / rate);
            var v = env * (Math.Sin(2 * Math.PI * 150 * i / rate) * 0.7
                           + Math.Sin(2 * Math.PI * 300 * i / rate) * 0.2
                           + Math.Sin(2 * Math.PI * 450 * i / rate) * 0.1);
            var s = (short)(v * 12000);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }

        foreach (var factor in new[] { 1.5, 1.75, 2.0 })
        {
            var fast = TimeStretch.Speed(pcm, factor);
            var seconds = fast.Length / (rate * 2.0);
            Check.That(Math.Abs(seconds - 4 / factor) < 0.15,
                $"{factor}倍の長さが {seconds:0.00}秒（期待 {4 / factor:0.00}）");

            // 零交差の数でピッチを見る。素の速度変更なら倍率ぶん増える
            int Crossings(byte[] b)
            {
                var n = 0;
                short prev = 0;
                for (var i = 0; i < b.Length / 2; i++)
                {
                    var s = (short)(b[i * 2] | (b[i * 2 + 1] << 8));
                    if (prev <= 0 && s > 0) n++;
                    prev = s;
                }
                return n;
            }
            var hz = Crossings(fast) / seconds;
            Check.That(Math.Abs(hz - 150) < 25, $"{factor}倍でピッチが {hz:0}Hz に動いた");

            var peak = 0;
            for (var i = 0; i < fast.Length / 2; i++)
                peak = Math.Max(peak, Math.Abs((int)(short)(fast[i * 2] | (fast[i * 2 + 1] << 8))));
            Check.That(peak is > 4000 and < 32000, $"{factor}倍の水準が {peak}");
        }

        Check.Equal(1.0, TimeStretch.FactorFor(1.5), "短い命令は速くしない");
        Check.Equal(1.5, TimeStretch.FactorFor(4), "ふつうの依頼");
        Check.Equal(2.0, TimeStretch.FactorFor(20), "長い発話");
        Check.Equal(1.5, TimeStretch.FactorFor(20, 1.5), "設定の上限");

        var wav = TimeStretch.Wav(pcm);
        Check.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4), "wav");
        Check.Equal(pcm.Length + 44, wav.Length, "wav の長さ");
        return Task.CompletedTask;
    }

    public static Task StripWakeWord()
    {
        foreach (var (input, expected) in new[]
        {
            ("ミューズ、音楽を止めて。", "音楽を止めて。"),
            ("ミューズ 音楽を止めて", "音楽を止めて"),
            ("ミューズ。", ""),
            ("ミューズ", ""),
            ("ーズ、止めて", "止めて"),               // 頭が欠けた尻尾
            ("Muse, 止めて", "止めて"),
            ("音楽を止めて。", "音楽を止めて。"),        // 合言葉が入っていない回
            ("ミュージックをかけて", "ミュージックをかけて"),   // 別の語の一部
            ("ミューズ、ミューズの件だけど", "ミューズの件だけど"),  // 文の中は触らない
            ("", ""),
        })
            Check.Equal(expected, WakeText.Strip(input), $"「{input}」");
        return Task.CompletedTask;
    }

    public static Task MaxUtteranceAndScale()
    {
        // 喋りっぱなしでも上限で畳む
        var t = Track(Seq(10000, (false, 150), (true, 120000)),
            config: EndpointingConfig.Defaults with { MaxUtteranceSec = 20 });
        Check.Equal(UtteranceState.Done, t.State, "上限");
        Check.That(t.HitMaxUtterance, "上限の印");

        // 「もっと待って」の倍率が実際の締切に効く
        var slow = Track(Seq(10000, (false, 150), (true, 1200), (false, 6000)),
            tail: "音楽 を 止め て",
            config: EndpointingConfig.Defaults with { Scale = 1.8 });
        var normal = Track(Seq(10000, (false, 150), (true, 1200), (false, 6000)),
            tail: "音楽 を 止め て");
        Check.That(slow.NowMs > normal.NowMs + 300,
            $"倍率が効いていない: {normal.NowMs} -> {slow.NowMs}");
        return Task.CompletedTask;
    }

    public static Task FarVoiceStillCountsAsSpeech()
    {
        // 実機の部屋は RMS 0.0002 前後。ベッドから離れた声を RMS 0.0009
        // （目の前の 0.008 の約9分の一）と置いても、続きとして数えて
        // 言い終わりまで畳めること。絶対値の下限 0.0012 のままでは
        // ここが全部無音になり、合言葉だけの通話になっていた
        var vad = new VoiceActivity();
        for (var i = 0; i < 400; i++) vad.Learn(0.0002);
        Check.That(vad.Threshold < 0.0009, $"しきい値が高すぎる: {vad.Threshold:0.0000}");
        Check.That(vad.Threshold > 0.0002 * 2, $"部屋のノイズに近すぎる: {vad.Threshold:0.0000}");

        var chunks = new List<AudioChunk>();
        var t = 10000L;
        void Add(double rms, int ms)
        {
            for (var i = 0; i < ms / Chunk; i++, t += Chunk)
                chunks.Add(new AudioChunk(new byte[1600], t, Chunk, rms, rms * 4));
        }
        Add(0.0002, 200); Add(0.0009, 1500); Add(0.0002, 4000);
        var tracker = new UtteranceTracker(EndpointingConfig.Defaults, vad, 10000, []);
        foreach (var c in chunks)
            if (tracker.Add(c) is UtteranceState.Done or UtteranceState.WakeOnly) break;
        Check.Equal(UtteranceState.Done, tracker.State, "離れた声の続き");
        Check.That(tracker.SpeechMs >= 1000, $"声が数えられていない: {tracker.SpeechMs}ms");
        return Task.CompletedTask;
    }

    public static Task NormalizeLiftsVoiceNotTheRoom()
    {
        // 16kHz で、部屋のノイズ（振幅0.001）の中に小さい声（振幅0.02）を置く
        var rate = 16000;
        var n = rate * 3;
        var pcm = new byte[n * 2];
        var rnd = new Random(7);
        for (var i = 0; i < n; i++)
        {
            var v = (rnd.NextDouble() - 0.5) * 0.002;
            if (i > rate / 2 && i < rate * 2)
                v += Math.Sin(2 * Math.PI * 140 * i / rate) * 0.02
                     * (0.6 + 0.4 * Math.Sin(2 * Math.PI * 3 * i / rate));
            var o = (short)Math.Round(Math.Clamp(v, -1, 1) * 32767);
            pcm[i * 2] = (byte)(o & 0xFF); pcm[i * 2 + 1] = (byte)((o >> 8) & 0xFF);
        }
        var r = AudioNormalize.Apply(pcm);
        Check.That(r.PeakAfter is > 0.55 and < 0.85, $"声の水準: {r.PeakAfter:0.000}");
        Check.That(r.Gain > 10, $"倍率: {r.Gain:0.0}");

        double Rms(byte[] b, int from, int to)
        {
            double sum = 0; var c = 0;
            for (var i = from; i < to; i++, c++)
            {
                var v = (short)(b[i * 2] | (b[i * 2 + 1] << 8)) / 32768.0;
                sum += v * v;
            }
            return Math.Sqrt(sum / c);
        }
        var noiseBefore = Rms(pcm, rate * 2 + rate / 2, n);
        var noiseAfter = Rms(r.Pcm, rate * 2 + rate / 2, n);
        // ノイズは声と同じ倍率では持ち上がらない（沈めた分だけ差が出る）
        Check.That(noiseAfter < noiseBefore * r.Gain * 0.4,
            $"ノイズが一緒に上がっている: {noiseBefore:0.0000} -> {noiseAfter:0.0000} (gain {r.Gain:0.0})");

        // 目の前の大きい声は下げて揃える。割れさせない
        var loud = (byte[])pcm.Clone();
        for (var i = 0; i < n; i++)
        {
            var v = (short)(loud[i * 2] | (loud[i * 2 + 1] << 8)) / 32768.0 * 40;
            var o = (short)Math.Round(Math.Clamp(v, -1, 1) * 32767);
            loud[i * 2] = (byte)(o & 0xFF); loud[i * 2 + 1] = (byte)((o >> 8) & 0xFF);
        }
        var r2 = AudioNormalize.Apply(loud);
        Check.That(r2.PeakAfter <= 0.85, $"大きい声が割れる: {r2.PeakAfter:0.000}");
        return Task.CompletedTask;
    }
}
