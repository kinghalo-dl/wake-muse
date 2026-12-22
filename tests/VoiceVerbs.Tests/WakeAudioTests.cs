using WakeMuse.VoiceVerbs;

// 合言葉の感度の部品。区間の切り出し、マイクの試す順、聞き直しの整え、
// 設定の読み取り。認識そのものが布団からの声で通るかは実機の Vosk で
// 合成音声を劣化させて測ってある（2026-12-19）し、最後は本人の声が要る。
static class WakeAudioTests
{
    public static Task SegmentsFireEarlyAndAtTheEnd()
    {
        var t = new SpeechSegmentTracker();
        (SpeechSegmentTracker.Signal Signal, long FromMs, long ToMs, long VoicedMs) r = default;
        // 「ミューズ、今日の天気は」相当。声が続く途中で早い聞き直しが1回だけ出る
        var early = 0;
        for (long ms = 0; ms < 2500; ms += 50)
        {
            var x = t.Advance(ms, ms + 50, loud: ms is >= 500 and < 2000);
            if (x.Signal == SpeechSegmentTracker.Signal.Early) { early++; Check.Equal(500L, x.FromMs, "区間の頭"); }
            if (x.Signal == SpeechSegmentTracker.Signal.Ended) r = x;
        }
        Check.Equal(1, early, "早い聞き直しは区間に1回");
        // 無音450msで区間が閉じる
        Check.Equal(SpeechSegmentTracker.Signal.Ended, r.Signal, "区間の終わり");
        Check.Equal(500L, r.FromMs, "終わりの区間の頭");
        Check.Equal(2000L, r.ToMs, "区間の末尾は最後の声まで");

        // 物音1つ（100ms）は区間にしない
        var blip = new SpeechSegmentTracker();
        var any = false;
        for (long ms = 0; ms < 2000; ms += 50)
            any |= blip.Advance(ms, ms + 50, loud: ms is >= 500 and < 600).Signal != SpeechSegmentTracker.Signal.None;
        Check.That(!any, "物音で聞き直しが走った");

        // 合言葉だけ（600ms）は早い合図なしで、終わりだけ
        var only = new SpeechSegmentTracker();
        var signals = new List<SpeechSegmentTracker.Signal>();
        for (long ms = 0; ms < 2500; ms += 50)
        {
            var x = only.Advance(ms, ms + 50, loud: ms is >= 500 and < 1100);
            if (x.Signal != SpeechSegmentTracker.Signal.None) signals.Add(x.Signal);
        }
        Check.That(signals is [SpeechSegmentTracker.Signal.Ended], $"合言葉だけの合図: {string.Join(",", signals)}");
        return Task.CompletedTask;
    }

    public static Task PhysicalMicBeatsTheVirtualOne()
    {
        var devices = new[]
        {
            ("ng", "NGENUITY - Microphone (HyperX Virtual Audio Device)"),
            ("cam", "マイク (Logitech StreamCam)"),
            ("solo", "マイク (HyperX SoloCast 2)"),
            ("nv", "マイク (NVIDIA Broadcast)"),
        };
        // 実機の形。ミキサーの選択も既定も仮想マイク
        var ordered = CaptureDeviceOrder.Order(devices, d => d.Item1, d => d.Item2, "ng", "ng", preferPhysical: true);
        Check.Equal("solo", ordered[0].Item1, "実マイクが先頭でない");
        Check.That(ordered.FindIndex(d => d.Item1 == "ng") > ordered.FindIndex(d => d.Item1 == "cam"),
            "仮想マイクが実マイクの後ろでない");
        // 本人が名指しした回（preferPhysical=false）は仮想でも尊重する
        var explicitOrder = CaptureDeviceOrder.Order(devices, d => d.Item1, d => d.Item2, "ng", "ng", preferPhysical: false);
        Check.Equal("ng", explicitOrder[0].Item1, "名指しを尊重していない");
        // 名指しが実マイクならそれが先頭
        var named = CaptureDeviceOrder.Order(devices, d => d.Item1, d => d.Item2, "cam", "ng", preferPhysical: true);
        Check.Equal("cam", named[0].Item1, "実マイクの名指し");
        // 専用マイクが居らずカメラと仮想だけなら、仮想の名指しを保つ
        var noDedicated = CaptureDeviceOrder.Order(
            devices.Where(d => d.Item1 != "solo").ToArray(), d => d.Item1, d => d.Item2, "ng", "ng", preferPhysical: true);
        Check.Equal("ng", noDedicated[0].Item1, "専用マイクが無いのにカメラへ移った");
        return Task.CompletedTask;
    }

    public static Task RedecodeNormalizesTheWholeSegment()
    {
        // 布団からの声相当。生ピーク0.01、言い始めはさらに小さい
        var xs = new double[16000];
        for (var i = 0; i < xs.Length; i++)
        {
            var env = i < 4000 ? 0.002 : 0.01;
            xs[i] = env * (Math.Sin(2 * Math.PI * 140 * i / 16000) * 0.7
                           + Math.Sin(2 * Math.PI * 2400 * i / 16000) * 0.3);
        }
        var raw = new byte[xs.Length * 2];
        for (var i = 0; i < xs.Length; i++)
        {
            var v = (short)Math.Round(xs[i] * 32767);
            raw[i * 2] = (byte)(v & 0xFF); raw[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        var pcm = WakeAudioFilter.PrepareRedecode([raw], shelf: 1.5);
        var samples = WakeAudioFilter.ToSamples([pcm]);
        Check.Equal(16000 + 4800 * 2, samples.Length, "前後の無音パッド");
        var peak = samples.Max(x => Math.Abs(x));
        Check.That(peak is > 0.85 and <= 0.91, $"区間ピークで正規化されていない: {peak}");
        Check.That(samples[..4800].All(x => x == 0), "頭のパッドが無音でない");
        // 高域の棚。棚なしより2.4kHzの成分が相対的に立つ
        double HighEnergy(double[] a)
        {
            double s = 0; for (var i = 1; i < a.Length; i++) s += Math.Pow(a[i] - a[i - 1], 2); return s;
        }
        var flat = WakeAudioFilter.ToSamples([WakeAudioFilter.PrepareRedecode([raw], shelf: 0)]);
        Check.That(HighEnergy(samples) > HighEnergy(flat) * 1.5, "高域の棚が効いていない");
        Check.Equal(0, WakeAudioFilter.PrepareRedecode([new byte[3200]], 1.5).Length, "無音の区間");
        // 今朝の聞き直し失敗相当。生ピーク0.040でも目標の0.9まで上げる
        var quiet = new double[16000];
        for (var i = 0; i < quiet.Length; i++)
            quiet[i] = 0.040 * Math.Sin(2 * Math.PI * 180 * i / 16000);
        var quietRaw = new byte[quiet.Length * 2];
        for (var i = 0; i < quiet.Length; i++)
        {
            var v = (short)Math.Round(quiet[i] * 32767);
            quietRaw[i * 2] = (byte)(v & 0xFF); quietRaw[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        var quietPeak = WakeAudioFilter.ToSamples([WakeAudioFilter.PrepareRedecode([quietRaw], shelf: 1.5)])
            .Max(x => Math.Abs(x));
        Check.That(quietPeak is > 0.85 and <= 0.91, $"peak 0.040 が正規化されていない: {quietPeak}");
        return Task.CompletedTask;
    }

    public static Task SensitivityConfigFallsBackAndClamps()
    {
        Check.Equal(WakeSensitivityConfig.Defaults, WakeSensitivityConfig.Parse(null), "ファイルなし");
        Check.Equal(WakeSensitivityConfig.Defaults, WakeSensitivityConfig.Parse("{壊れた"), "壊れたJSON");
        Check.Equal(WakeSensitivityConfig.Defaults, WakeSensitivityConfig.Parse("{\"schema\":2}"), "知らないschema");
        var c = WakeSensitivityConfig.Parse(
            "{\"schema\":1,\"max_gain\":9999,\"shelf\":-3,\"redecode\":false,\"redecode_confidence\":0.01}");
        Check.Equal(256.0, c.MaxGain, "増幅の上限");
        Check.Equal(0.0, c.Shelf, "棚の下限");
        Check.That(!c.Redecode, "聞き直しオフ");
        Check.Equal(0.2, c.RedecodeConfidence, "信頼度の下限");
        Check.That(c.PreferPhysicalMic, "書かれていない項目は既定値");
        return Task.CompletedTask;
    }

    public static Task RecognizerClockSurvivesResetsAndGaps()
    {
        // 2026-12-20 の実機不具合。libvosk の Reset() は語ごとの時刻を
        // 0へ戻さないので、時刻は流した総時間の上で累積する。
        // 16kHz 16bit の50msチャンクは1600バイト
        const int chunk = 1600;
        var c = new RecognizerClock();
        for (long ms = 0; ms < 10000; ms += 50) c.NoteFeed(ms, chunk);
        Check.Equal(10000L, c.FedMs, "流した総時間");
        Check.Equal(9500L, c.ToAudioMs(9.5), "連続している間の語の時刻");

        // 発話の間は流すのを止め、終わりに Reset() する。音の時刻は
        // 15秒へ進んでいるが、認識器の時刻は10秒の続きから始まる。
        // 「リセットした所が起点」だと、ここが5秒ずれる
        c.NoteFeed(15000, chunk);
        Check.Equal(15000L, c.ToAudioMs(10.0), "発話を挟んだ直後の語の時刻");
        for (long ms = 15050; ms < 20000; ms += 50) c.NoteFeed(ms, chunk);
        Check.Equal(19800L, c.ToAudioMs(14.8), "発話のあとに流し続けた語の時刻");

        // 取得のやり直し。音の時刻は0へ戻り、認識器の時刻は15秒のまま
        c.NoteFeed(0, chunk);
        Check.Equal(0L, c.ToAudioMs(15.0), "取得をやり直した直後");
        Check.Equal(-1L, c.ToAudioMs(-1), "語ごとの時刻が無い回");

        // キューが溢れて1秒落とした回も、同じ式で合う
        c.NoteFeed(1050, chunk);
        Check.Equal(1050L, c.ToAudioMs(15.05), "チャンクを落とした直後");

        // 認識器そのものを作り直したときだけ0へ戻る
        c.ResetForNewRecognizer();
        c.NoteFeed(500, chunk);
        Check.Equal(500L, c.ToAudioMs(0), "作り直した認識器の先頭");
        return Task.CompletedTask;
    }

    public static Task HeadRescueNeedsTwoWindowsAndNoDecoy()
    {
        // 2026-12-20 実機の形。続きがくっついた区間は全体で語が出ず、
        // 頭の窓では合言葉が戻る。窓の長さを振っても同じ位置に出る回だけ拾う
        WakeHeadRescue.Hit H(int w, double c, long start = 10080, long end = 10460) => new(start, end, c, w);
        var real = WakeHeadRescue.Decide(
            [H(550, 0.69), H(700, 0.59), H(850, 0.52), null], 10000, 0.42, decoyAtHead: false);
        Check.That(real is not null, "続き付きの合言葉を救えていない");
        Check.Equal(0.69, real!.Confidence, "信頼度は一番高い窓");
        Check.Equal(10460L, real.WakeEndMs, "合言葉の末尾");

        // 「ミュージック」を短い窓で切った形。短い窓だけ合言葉に見える
        Check.That(WakeHeadRescue.Decide(
            [H(550, 0.85), null, null, null], 10000, 0.42, decoyAtHead: false) is null,
            "窓1つだけの当たりで発火した");
        // 全体を読んで頭に当て馬が見えていた回は、窓が揃っても救わない
        Check.That(WakeHeadRescue.Decide(
            [H(550, 0.82), H(700, 0.85), null, null], 10000, 0.42, decoyAtHead: true) is null,
            "当て馬が見えていたのに救った");
        // しきい値未満が混ざる回は、有効な窓が2つに届かなければ拾わない
        Check.That(WakeHeadRescue.Decide(
            [H(550, 0.48), H(700, 0.27), H(850, 0.32), null], 10000, 0.42, decoyAtHead: false) is null,
            "しきい値未満の窓まで数えた");
        // 区間の頭ではない当たり（動画の文の途中）は数えない
        Check.That(WakeHeadRescue.Decide(
            [H(550, 0.9, start: 13000, end: 13400), H(700, 0.9, start: 13000, end: 13400)],
            10000, 0.42, decoyAtHead: false) is null,
            "区間の頭ではない合言葉で発火した");
        // 末尾は真ん中の窓。短い窓の切りすぎと長い窓の寄りを避ける
        var middle = WakeHeadRescue.Decide(
            [H(550, 0.6, end: 10380), H(700, 0.6, end: 10460), H(850, 0.6, end: 10600)],
            10000, 0.42, decoyAtHead: false);
        Check.Equal(10460L, middle!.WakeEndMs, "末尾が真ん中でない");

        // 本数を減らす分。判定を変えない打ち切りだけを許す
        Check.That(WakeHeadRescue.StillPossible(0, 4) && WakeHeadRescue.StillPossible(0, 2)
                   && WakeHeadRescue.StillPossible(1, 1),
            "届く回まで打ち切っている");
        Check.That(!WakeHeadRescue.StillPossible(0, 1) && !WakeHeadRescue.StillPossible(1, 0),
            "届かない回を読み続けている");
        // 2つ当たっても打ち切らない。残りが当たれば真ん中も信頼度も
        // 変わるので、そこで止めると録音の起点が変わってしまう
        Check.That(WakeHeadRescue.StillPossible(2, 2), "2つで打ち切ると判定が変わる");
        // 打ち切った形（3つ外れて残りを読まない）と、残りを読んで
        // 外れた形と、当たった形で、結論が同じであること
        foreach (var rest in new WakeHeadRescue.Hit?[] { null, H(1000, 0.9), H(1000, 0.2) })
            Check.That(WakeHeadRescue.Decide([null, null, null], 10000, 0.42, false) is null
                       && WakeHeadRescue.Decide([null, null, null, rest], 10000, 0.42, false) is null,
                "打ち切りで結論が変わった");
        // 有効の線は Decide と同じ1か所。しきい値、頭の範囲の両端
        Check.That(WakeHeadRescue.IsValid(H(550, 0.42), 10000, 0.42), "しきい値ちょうどは有効");
        Check.That(!WakeHeadRescue.IsValid(H(550, 0.419), 10000, 0.42), "しきい値未満を数えた");
        Check.That(!WakeHeadRescue.IsValid(null, 10000, 0.42), "当たりが無い窓を数えた");
        Check.That(WakeHeadRescue.IsValid(H(550, 0.9, start: 9300, end: 9700), 10000, 0.42),
            "区間の700ms前ちょうどは頭");
        Check.That(!WakeHeadRescue.IsValid(H(550, 0.9, start: 9299, end: 9700), 10000, 0.42),
            "前の発話の合言葉を数えた");
        return Task.CompletedTask;
    }
}
