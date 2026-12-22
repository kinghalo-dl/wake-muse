using System.Diagnostics;
using WakeMuse.BridgeEngine;
using WakeMuse.VoiceVerbs;

// 音声動詞の、実機なしで書ける分。振り分け、知らない動詞と読めない引数、
// steps の部分失敗、音声ウィンドウの時刻判定、天気キャッシュの鮮度、
// そして「長いジョブの後ろに停止が並ばない」こと。最後の1つはタイミング
// 頼みにせず、仕事を門で確実に止めた状態を作ってから停止を投入する。
// SMTC / CoreAudio / Win32 の中身は実機でしか分からないので、ここでは
// 偽物が「呼ばれたこと」と「戻り値の形」だけを見る。

var tests = new (string Name, Func<Task> Run)[]
{
    ("停止は曲名を残して返し、鳴っていないときは勝手に鳴らさない", Tests.MediaStopKeepsTitle),
    ("次は題名が古いままなら degraded で申告する", Tests.MediaNextStale),
    ("音量は前後を返し、正の値では消音を解く", Tests.Volume),
    ("知らない動詞と読めない payload だけが致命扱い", Tests.UnknownAndBadArgs),
    ("steps は1手転んでも残りが進み、手ごとに返る", Tests.StepsPartialFailure),
    ("動詞の口は verb-interface の形（resume・target5種・query・steps）", Tests.VerbInterface),
    ("棚卸しとメモと status の構成", Tests.InventoryAndMemo),
    ("長いジョブと入力シナリオの最中でも停止が通る", Tests.VerbLaneDoesNotQueue),
    ("同じレーンでは停止と音量が開く系を追い越す", Tests.UrgentPriorityWins),
    ("スナップショットは前面だけ取り直す", Tests.Snapshot),
    ("天気は失敗しても古い値を時刻付きで返し、地点を覚える", Tests.WeatherCacheFreshness),
    ("温める先が未決定のときは何も開かない", Tests.WarmerUnconfigured),
    ("開く系は構造で返し、割れた候補と未確認を隠さない", Tests.OpenVerbs),
    ("status は保持分をそのまま返し、fresh のときだけ取り直す", Tests.StatusHeld),
    ("切ってあるカテゴリの値は状態確認からも他の出口からも落ち、範囲がオフなら1つも変わらない", Tests.ScopedValuesDropEverywhere),
    ("ルーチンの手ごと・温め・一覧・ハートビート・古いログの残りの出口からも落ちる", Tests.ScopedValuesRemainingExits),
    ("無音の待ちは手元の正本と数値が一致し、壊れた設定では既定値に落ちる", Tests.EndpointingMatchesPython),
    ("voice.wait は検証してから書き、読み手がその倍率を拾う。壊れた config は今のファイルを残す", Tests.VoiceWaitVerb),
    ("合言葉だけなら通話へ行き、物音1つでは取り消さない", UtteranceTests.WakeOnlyGoesToCall),
    ("短い命令は短い無音で送る", UtteranceTests.ShortCommandIsQuick),
    ("けど・からで止まれば長く待ち、言い切りはそこで切る", UtteranceTests.ContinuationTailHoldsLonger),
    ("あとから出た語尾で締切が伸び、縮むことはない", UtteranceTests.LateTailExtendsDeadline),
    ("リングバッファが続きの頭を持ち、末尾の無音は流さない", UtteranceTests.RingKeepsTheHead),
    ("VAD は部屋のノイズに追い、声には追いつかない", UtteranceTests.VadFollowsTheRoom),
    ("ピッチを保ったまま速くなり、水準も壊れない", UtteranceTests.StretchKeepsPitchAndLevel),
    ("先頭の合言葉だけを落とし、別の語は触らない", UtteranceTests.StripWakeWord),
    ("喋りっぱなしは上限で畳み、もっと待っての倍率が効く", UtteranceTests.MaxUtteranceAndScale),
    ("ベッドから離れた小さい声も続きとして数える", UtteranceTests.FarVoiceStillCountsAsSpeech),
    ("正規化は声を持ち上げ、部屋のノイズは一緒に上げない", UtteranceTests.NormalizeLiftsVoiceNotTheRoom),
    ("声の区間は途中で1回と終わりに聞き直しの合図を出し、物音では出さない", WakeAudioTests.SegmentsFireEarlyAndAtTheEnd),
    ("仮想マイクより実マイクを先に掴み、本人の名指しは尊重する", WakeAudioTests.PhysicalMicBeatsTheVirtualOne),
    ("聞き直しは区間全体を正規化して高域を戻す", WakeAudioTests.RedecodeNormalizesTheWholeSegment),
    ("感度の設定は壊れていれば既定値に落ち、値は範囲に収める", WakeAudioTests.SensitivityConfigFallsBackAndClamps),
    ("認識器の時刻は Reset と発話と取得のやり直しを挟んでも音の時刻へ戻る", WakeAudioTests.RecognizerClockSurvivesResetsAndGaps),
    ("続きがくっついた区間は頭の窓2つ以上で救い、当て馬と窓1つでは発火しない", WakeAudioTests.HeadRescueNeedsTwoWindowsAndNoDecoy),
    ("登録アプリは台帳の材料を返し、パスと前面化で開く", Tests.Apps),
    ("開いた窓は前面ではなく窓の差で特定し、タブと起動画面も分ける", WindowTests.Identification),
    ("call.end は叩かれたらそのまま終わらせ、通話が無ければ切らない", Tests.CallEnd),
};

if (args.Length > 0)
    tests = tests.Where(t => args.Any(a => t.Name.Contains(a))).ToArray();

var passed = 0;
var failed = new List<string>();
foreach (var (name, run) in tests)
{
    var watch = Stopwatch.StartNew();
    try
    {
        var task = run();
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))) != task)
            throw new TimeoutException("20秒で終わりませんでした（詰まりの疑い）");
        await task;
        passed++;
        Console.WriteLine($"  OK   {name}  ({watch.ElapsedMilliseconds}ms)");
    }
    catch (Exception ex)
    {
        failed.Add(name);
        Console.WriteLine($"  NG   {name}\n       {ex.Message}");
    }
}

Console.WriteLine($"\n{passed}/{tests.Length} 通過");
return failed.Count == 0 ? 0 : 1;

static class Check
{
    public static void That(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Equal(object? expected, object? actual, string what)
    {
        if (!Equals(expected, actual))
            throw new Exception($"{what}: 期待 {expected ?? "null"} / 実際 {actual ?? "null"}");
    }
}

// ── 偽物 ─────────────────────────────────────────────────────────────────────

sealed class FakeMedia : IMediaSessions
{
    public List<MediaSessionInfo> Current = new();
    public string? UnavailableReason { get; set; }
    public List<string> Keys = new();
    public bool Accept = true;
    public string[] Degraded = Array.Empty<string>();

    public IReadOnlyList<MediaSessionInfo> Sessions() => Current.ToList();

    public Task<MediaControlOutcome> ControlAsync(string action, string? session,
        double? seekSec, double? deltaSec, CancellationToken token)
    {
        var before = Current.FirstOrDefault(s => s.State == "playing") ?? Current.FirstOrDefault();
        if (before is null)
            return Task.FromResult(new MediaControlOutcome(false, false, null, null, Array.Empty<string>()));
        var after = before with
        {
            State = action switch
            {
                "play" => "playing",
                "pause" or "stop" => "paused",
                _ => before.State,
            },
            // 止めた後にセッションが題名を落とす形を再現する
            Title = action is "stop" or "pause" ? null : before.Title,
        };
        return Task.FromResult(new MediaControlOutcome(true, Accept, before, after, Degraded,
            Accept ? null : "受け付けませんでした"));
    }

    public bool SendMediaKey(string action)
    {
        Keys.Add(action);
        return true;
    }
}

sealed class FakeVolume : IAudioVolume
{
    public int Value = 45;
    public bool Muted;
    public int Reads;
    public VolumeState Get() { Reads++; return new VolumeState(Value, Muted, "スピーカー (テスト)"); }
    public void SetVolume(int value) => Value = value;
    public void SetMuted(bool muted) => Muted = muted;
}

sealed class FakeWindows : IWindowOps, IWarmerHost
{
    public ForegroundInfo Front = new("動画の題名 - YouTube", "chrome", 123, 999, @"\\.\DISPLAY1",
        new WindowRect(0, 0, 1920, 1080));
    public int ForegroundReads;
    public OpenOutcome? NextOpen;
    public List<string> Opened = new();
    public int WarmLaunches;
    public bool WarmPresent;

    public ForegroundInfo Foreground() { ForegroundReads++; return Front; }
    public IReadOnlyList<WindowInfo> Windows() => new[]
    {
        new WindowInfo(Front.Title, Front.Process, Front.Pid, Front.Monitor, true),
    };

    public OpenAppRequest? LastApp;
    public IReadOnlyList<InstalledApp> InstalledApps() => new[]
    {
        new InstalledApp("Game", @"C:\ProgramData\Start\Game.lnk"),
        new InstalledApp("Editor", @"C:\ProgramData\Start\Editor.lnk"),
    };
    public Task<OpenOutcome> OpenAppAsync(OpenAppRequest request, CancellationToken token)
    {
        LastApp = request;
        Opened.Add("app:" + (request.Label ?? request.Path));
        return Task.FromResult(NextOpen ?? new OpenOutcome(null, null, new()
        {
            ["already_running"] = false, ["how"] = "path", ["label"] = request.Label,
            ["pid"] = 42, ["title"] = request.Label, ["placed"] = request.MonitorRect is not null,
            ["verified"] = true,
        }, Array.Empty<string>()));
    }

    public Task<OpenOutcome> OpenUrlAsync(OpenUrlRequest request, CancellationToken token)
    {
        Opened.Add("url:" + request.Url);
        return Task.FromResult(NextOpen ?? new OpenOutcome(null, null, new()
        {
            ["url"] = request.Url, ["title"] = "ページ", ["process"] = "chrome",
            ["placed"] = false, ["verified"] = true,
        }, Array.Empty<string>()));
    }

    public OpenOutcome Focus(string? titleContains, int? pid) =>
        new(null, null, new() { ["title"] = Front.Title, ["process"] = "chrome", ["pid"] = 123 },
            Array.Empty<string>());

    public Task<OpenOutcome> CloseAsync(string? titleContains, int? pid, bool force, CancellationToken token) =>
        Task.FromResult(new OpenOutcome(null, null, new()
        {
            ["closed"] = !force, ["title"] = Front.Title,
            ["asked_to_save"] = false, ["forced"] = force,
        }, Array.Empty<string>()));

    public IReadOnlyList<MonitorInfo> Monitors() => new[]
    {
        new MonitorInfo("main", "メイン", @"\\.\DISPLAY1", new(0,0,1920,1080), new(0,0,1920,1040), true, 1.0),
        new MonitorInfo("mon-abc-1", "Sub", @"\\.\DISPLAY2", new(1920,0,1920,1080), new(1920,0,1920,1040), false, 1.25),
    };
    public (IReadOnlyList<string>, IReadOnlyList<string>) AudioDevices() =>
        (new[] { "スピーカー" }, new[] { "マイク" });

    public WarmOutcome Check(WarmTarget target) =>
        new(WarmPresent, false, new() { ["window_title"] = WarmPresent ? "音楽" : null },
            Array.Empty<string>());

    public Task<WarmOutcome> EnsureAsync(WarmTarget target, CancellationToken token)
    {
        if (WarmPresent) return Task.FromResult(Check(target));
        WarmLaunches++;
        WarmPresent = true;
        return Task.FromResult(new WarmOutcome(true, true,
            new() { ["window_title"] = "音楽", ["minimized"] = target.Minimized }, Array.Empty<string>()));
    }
}


sealed class FakeCallControl : ICallControl
{
    public bool CallActive { get; set; }
    public int EndCalls;
    public bool EndResult = true;
    public Task<bool> EndCallAsync() { EndCalls++; return Task.FromResult(EndResult); }
}

sealed class Harness
{
    public FakeMedia Media = new();
    public FakeVolume Volume = new();
    public FakeWindows Windows = new();
    public FakeCallControl Call = new();
    public ContextSnapshotService Snapshot = null!;
    public WeatherCache Weather = null!;
    public MediaWarmer Warmer = null!;
    public VerbDispatcher Dispatcher = null!;
    public SnapshotFlags Flags = new(false, false, true);
    public HashSet<string> Disabled = new();   // 「触ってよい範囲」で切ってあるカテゴリ
    public string Directory = Path.Combine(Path.GetTempPath(), "voice-verbs-" + Guid.NewGuid().ToString("N"));

    public Harness(Func<string, CancellationToken, Task<string>>? fetch = null,
        Func<DateTimeOffset>? now = null)
    {
        Snapshot = new ContextSnapshotService(Media, Volume, Windows, () => Flags, () => Disabled);
        Weather = new WeatherCache(Directory,
            new WeatherLocation("大阪市", 34.69379, 135.50107),
            fetch ?? ((_, _) => Task.FromResult(Tests.Forecast)), now);
        Warmer = new MediaWarmer(Directory, Windows);
        Dispatcher = new VerbDispatcher(new VerbServices(Media, Volume, Windows, Snapshot, Weather, Warmer, Directory, Call));
    }

    public Task<VerbResult> Run(string payload) => Dispatcher.ExecuteAsync(payload);
}

static class Tests
{
    public const string Forecast = """
        {"current":{"time":"2026-12-19T08:00","temperature_2m":7.2,"weather_code":2},
         "daily":{"time":["2026-12-19","2026-12-20","2026-12-21"],
                  "weather_code":[2,3,61],
                  "temperature_2m_max":[12.1,10.0,9.5],
                  "temperature_2m_min":[3.0,2.5,4.0],
                  "precipitation_probability_max":[10,30,80]}}
        """;

    static MediaSessionInfo Song(string state = "playing", string? title = "作業用BGM") =>
        new("Chrome", title, "誰か", null, state, 123, 245, true);

    public static async Task CallEnd()
    {
        // 叩かれたら判定なしで終わらせる。それがこの道具の全部だ
        var h = new Harness();
        h.Call.CallActive = true;
        var r = await h.Run("""{"verb":"call.end"}""");
        Check.That(r.Ok, "call.end が成功していない: " + r.Error?.Message);
        Check.That(h.Call.EndCalls == 1, "終了の口が1回も呼ばれていない");
        Check.That(r.Data.TryGetValue("ended", out var e) && e is true, "ended が返っていない");

        // 通話が無ければ切らない（呼ばない）
        h = new Harness();
        r = await h.Run("""{"verb":"call.end"}""");
        Check.That(!r.Ok && r.Error?.Code == "no_call", "通話が無いのに成功している");
        Check.That(h.Call.EndCalls == 0, "通話が無いのに終了の口を呼んでいる");

        // 窓側が通らなかったら、成功とは言わない
        h = new Harness();
        h.Call.CallActive = true;
        h.Call.EndResult = false;
        r = await h.Run("""{"verb":"call.end"}""");
        Check.That(!r.Ok, "終了が通らなかったのに成功している");

        // 口そのものが無い組み立てでも、致命にはせず失敗で返す
        var bare = new VerbDispatcher(new VerbServices(h.Media, h.Volume, h.Windows,
            h.Snapshot, h.Weather, h.Warmer, h.Directory));
        r = await bare.ExecuteAsync("""{"verb":"call.end"}""");
        Check.That(!r.Ok && !r.Fatal, "口が無い回を致命扱いしている");

        // steps の中でも同じく通る
        h = new Harness();
        h.Call.CallActive = true;
        r = await h.Run("""{"steps":[{"verb":"volume.get"},{"verb":"call.end"}]}""");
        Check.That(r.Ok && h.Call.EndCalls == 1, "steps の中の call.end が通っていない");
    }

    public static async Task MediaStopKeepsTitle()
    {
        var h = new Harness();
        h.Media.Current.Add(Song());
        var r = await h.Run("""{"verb":"media.stop","args":{}}""");
        Check.That(r.Ok, "停止が通っていない: " + r.Error?.Message);
        Check.Equal("作業用BGM", r.Data["title"], "止める前の曲名");
        Check.Equal("playing", r.Data["state_before"], "state_before");
        Check.Equal("paused", r.Data["state_after"], "state_after");
        Check.That(r.HumanLine().StartsWith("止めました") && !r.HumanLine().Contains("作業用BGM"), "成功の1行に曲名が入っている: " + r.HumanLine());

        // 何も鳴っていないときは no_session。メディアキーは明示指定のときだけ
        var empty = new Harness();
        var none = await empty.Run("""{"verb":"media.stop"}""");
        Check.Equal("no_session", none.Status, "セッション無し");
        Check.That(!none.Fatal, "no_session はレコードを failed にしない");
        Check.Equal(0, empty.Media.Keys.Count, "勝手にメディアキーを送った");
        var fallback = await empty.Run("""{"verb":"media.stop","args":{"fallback_key":true}}""");
        Check.That(fallback.Ok && fallback.Degraded.Contains("result_unverified"),
            "メディアキーの分は未確認と申告するはず");

        // 受け付けないアプリは曲名を残したまま unsupported
        h.Media.Accept = false;
        var unsupported = await h.Run("""{"verb":"media.next"}""");
        Check.Equal("unsupported", unsupported.Status, "unsupported");
        Check.Equal("作業用BGM", unsupported.Data["title"], "unsupported でも曲名が残る");
    }

    public static async Task MediaNextStale()
    {
        var h = new Harness();
        h.Media.Current.Add(Song());
        h.Media.Degraded = new[] { "title_may_be_stale" };
        var r = await h.Run("""{"verb":"media.next"}""");
        Check.That(r.Ok, "次が通っていない");
        Check.Equal("作業用BGM", r.Data["title_before"], "title_before");
        Check.That(r.Degraded.Contains("title_may_be_stale"), "古い題名を新しい曲名として言っている");
    }

    public static async Task Volume()
    {
        var h = new Harness();
        h.Volume.Muted = true;
        var r = await h.Run("""{"verb":"volume.set","args":{"value":30}}""");
        Check.Equal(45, r.Data["volume_before"], "volume_before");
        Check.Equal(30, r.Data["volume_after"], "volume_after");
        Check.Equal(false, r.Data["muted"], "正の値では消音を解く");
        Check.Equal(true, r.Data["muted_before"], "muted_before");

        Check.Equal(40, (await h.Run("""{"verb":"volume.up"}""")).Data["volume_after"], "既定の刻み10");
        Check.Equal(0, (await h.Run("""{"verb":"volume.down","args":{"step":100}}""")).Data["volume_after"],
            "0で止まる");
        Check.Equal("bad_args", (await h.Run("""{"verb":"volume.set","args":{"value":140}}""")).Status,
            "範囲外は bad_args");
        Check.Equal("bad_args", (await h.Run("""{"verb":"volume.set"}""")).Status, "value 無し");
    }

    public static async Task UnknownAndBadArgs()
    {
        var h = new Harness();
        var unknown = await h.Run("""{"verb":"alarm.set","args":{}}""");
        Check.Equal("unknown_verb", unknown.Status, "アラームは作っていない");
        Check.That(unknown.Fatal, "知らない動詞はレコードを failed にする");
        Check.That((await h.Run("これはJSONではない")).Fatal, "読めない payload は failed");
        Check.That((await h.Run("")).Fatal, "空の payload は failed");

        var badArgs = await h.Run("""{"verb":"volume.set","args":{"value":"いい感じ"}}""");
        Check.Equal("bad_args", badArgs.Status, "数値でない value");
        Check.That(!badArgs.Fatal, "bad_args は処理済みとして done のまま返す");
        Check.Equal("bad_args",
            (await h.Run("""{"verb":"url.open","args":{"url":"file:///C:/secret.txt"}}""")).Status,
            "url.open は http/https だけ");
        Check.Equal("bad_args",
            (await h.Run("""{"verb":"app.open","args":{"monitor_rect":[0,0,0,100],"label":"x"}}""")).Status,
            "幅0の矩形");
    }

    public static async Task StepsPartialFailure()
    {
        var h = new Harness();
        h.Media.Current.Add(Song());
        var r = await h.Run("""
            {"id":"routine-1","steps":[
              {"verb":"volume.set","args":{"value":30}},
              {"verb":"app.open","args":{}},
              {"verb":"media.stop"},
              {"verb":"nonsense"}]}
            """);
        Check.That(!r.Ok, "部分失敗を全部成功と言っている");
        Check.Equal(4, r.Data["count"], "手数");
        Check.Equal(2, r.Data["failed"], "失敗した手数");
        Check.Equal(30, h.Volume.Value, "1手目は効いている");
        var steps = (List<object?>)r.Data["steps"]!;
        Check.Equal(4, steps.Count, "手ごとの結果");
        Check.That(((Dictionary<string, object?>)steps[2]!)["ok"] is true,
            "2手目が転んでも3手目は進むはず");
        Check.That(!r.Fatal, "steps の中の知らない動詞で全体を failed にしない");
    }

    public static async Task VerbInterface()
    {
        var h = new Harness();
        h.Media.Current.Add(Song("paused"));
        // アプリの動詞は media.resume。media.play は互換の別名
        Check.That((await h.Run("""{"verb":"media.resume"}""")).Ok, "media.resume が通らない");
        Check.That((await h.Run("""{"verb":"media.play"}""")).Ok, "media.play の別名が通らない");

        // 台帳で解決済みの target 5種
        foreach (var (payload, check) in new (string, Func<OpenAppRequest, bool>)[]
        {
            ("""{"verb":"app.open","args":{"label":"E","target":{"type":"exe","path":"C:\\E.exe","arguments":"--f","working_dir":"C:\\W"},"process":"E"}}""",
                r => r.Path == @"C:\E.exe" && r.Args == "--f" && r.WorkingDirectory == @"C:\W"),
            ("""{"verb":"app.open","args":{"target":{"type":"shortcut","path":"C:\\E.lnk"}}}""", r => r.Path!.EndsWith(".lnk")),
            ("""{"verb":"app.open","args":{"target":{"type":"folder","path":"C:\\W"}}}""", r => r.TargetType == "folder"),
            ("""{"verb":"app.open","args":{"target":{"type":"uri","uri":"ms-settings:"}}}""", r => r.Uri == "ms-settings:"),
            ("""{"verb":"app.open","args":{"target":{"type":"aumid","app_id":"X!App"}}}""", r => r.AppId == "X!App"),
        })
        {
            var r = await h.Run(payload);
            Check.That(r.Ok && check(h.Windows.LastApp!), "target が渡っていない: " + payload);
        }
        Check.Equal("bad_args",
            (await h.Run("""{"verb":"app.open","args":{"target":{"type":"nope"}}}""")).Status, "知らない type");
        // 名前だけの query はそのままホストの検索へ
        await h.Run("""{"verb":"app.open","args":{"query":"電卓"}}""");
        Check.Equal("電卓", h.Windows.LastApp!.Query, "query");

        // 複数手は最上位の steps でも読める
        var steps = await h.Run("""{"steps":[{"verb":"volume.get"},{"verb":"status"}]}""");
        Check.That(steps.ToJson()["steps"] is List<object?> { Count: 2 }, "最上位 steps");
        // 音声ウィンドウは無い。発話が無くても動詞は通る（門はトグル）
        Check.That((await new Harness().Run("""{"verb":"volume.get"}""")).Ok, "発話なしで落ちた");
    }

    public static async Task InventoryAndMemo()
    {
        var h = new Harness();
        var inv = await h.Run("""{"verb":"inventory.collect"}""");
        Check.That(inv.Ok, "棚卸しが通らない");
        var apps = (List<object?>)inv.Data["apps"]!;
        Check.That(apps.Count == 2 && ((Dictionary<string, object?>)apps[0]!).ContainsKey("target"),
            "アプリに target が無い");
        var services = (List<object?>)inv.Data["services"]!;
        Check.That(services.Cast<Dictionary<string, object?>>().All(s => s["logged_in"] is null),
            "logged_in を推測している");
        Check.That(((List<object?>)inv.Data["monitors"]!).Count == 2, "モニター");
        Check.Equal(45, inv.Data["current_volume"] is int v ? v : -1, "今の音量");

        var status = await h.Run("""{"verb":"status","args":{"fresh":true}}""");
        Check.That(status.Data.ContainsKey("monitors") && status.Data.ContainsKey("windows")
                   && status.Data["pc_control"] is true && status.Data["permission_level"] is 2,
            "status の構成");

        var folder = Path.Combine(h.Directory, "memo"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "memo.txt");
        var memo = await h.Run("{\"verb\":\"memo.add\",\"args\":{\"path\":" +
            System.Text.Json.JsonSerializer.Serialize(path) + ",\"text\":\"一言\"}}");
        Check.That(memo.Ok && File.ReadAllText(path).Contains("一言"), "メモ追記");
        var missing = await h.Run("{\"verb\":\"memo.add\",\"args\":{\"path\":" +
            System.Text.Json.JsonSerializer.Serialize(Path.Combine(h.Directory, "no", "x.txt")) +
            ",\"text\":\"x\"}}");
        Check.Equal("not_found", missing.Status, "無いフォルダは作らない");
    }

    /// <summary>
    /// 優先経路の合格条件。長いジョブ、長いシェル、排他の入力シナリオを
    /// 門で止めたままにして、verb レーンの停止がその後ろに並ばずに
    /// 終わることを見る。門を開ける前に停止が完了しているので、
    /// 「速かったから通った」ではなく構造で通っている。
    /// </summary>
    public static async Task VerbLaneDoesNotQueue()
    {
        var engine = new BridgeEngine();
        var gate = new TaskCompletionSource();
        var started = new CountdownEvent(3);

        async Task<WorkOutcome> Blocked(WorkContext ctx)
        {
            started.Signal();
            await gate.Task;
            return WorkOutcome.Ok("終わった");
        }

        var job = engine.StartJob(new ExecutionRequest { Id = "job", Kind = "job" }, Blocked);
        var shell = engine.Submit(new ExecutionRequest { Id = "shell", Kind = "shell" }, Blocked);
        var input = engine.Submit(new ExecutionRequest { Id = "input", Kind = "input" }, Blocked);
        Check.That(started.Wait(TimeSpan.FromSeconds(5)), "3件が走り出していない");

        // do.py の options_for と同じ指定。レーンを分けるだけで今のエンジンでも通る
        var stop = engine.Submit(new ExecutionRequest
        {
            Id = "verb-stop", Kind = "verb", Lane = "verb", Priority = 200, MaxConcurrent = 4,
            Timeout = TimeSpan.FromSeconds(30), QueueTimeout = TimeSpan.FromSeconds(20),
        }, _ => Task.FromResult(WorkOutcome.Ok("止めた")));

        var finished = await Task.WhenAny(stop.Completion, Task.Delay(TimeSpan.FromSeconds(2)));
        Check.That(finished == stop.Completion, "停止が2秒以内に戻らなかった（長いジョブの後ろに並んでいる）");
        Check.Equal("止めた", (await stop.Completion).Stdout, "停止の結果");
        Check.Equal("verb", (await stop.Completion).Lane, "停止のレーン");
        Check.That(!job.Completion.IsCompleted && !shell.Completion.IsCompleted
                   && !input.Completion.IsCompleted,
            "門を開ける前に長い方が終わっていた。これでは何も示せていない");

        // kind の既定値だけでも verb レーンに落ちる（送る側が lane を書き忘れても）
        Check.Equal(("verb", 4, false), BridgeDefaults.ForKind("verb"), "verb の既定レーン");

        gate.SetResult();
        await Task.WhenAll(job.Completion, shell.Completion, input.Completion);
    }

    /// <summary>
    /// 同じレーンの優先順位。空きを1件だけ生じさせ、その1枠を誰が取るかを見る。
    ///
    /// 前の形は4件の門を一度に開けていた。空きが4件できれば待機の2件は
    /// 並行に走り出すので、記録順はスケジューリング次第で、優先順位を
    /// 何も証明しないまま4回中3回転んでいた（2026-12-19 実機）。
    /// ここでは塞いでいる4件に別々の門を持たせ、1件だけ終わらせる。
    /// 拾われた仕事も自分の門で止まるので、次の空きは連鎖して生じない。
    /// 「止めてが走り出した時点で開いてはまだ待機」が構造で決まる。
    /// </summary>
    public static async Task UrgentPriorityWins()
    {
        var engine = new BridgeEngine();
        var order = new List<string>();
        var sync = new object();

        static TaskCompletionSource Gate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task WaitStarted(Task started, string name)
        {
            var finished = await Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds(5)));
            Check.That(finished == started, $"{name} が5秒で走り出さなかった（拾われていない）");
        }

        string[] Snapshot() { lock (sync) return order.ToArray(); }

        // レーンを4件で埋める。門は1件ずつ別で、全部走り出したことを確かめる
        var fillGates = Enumerable.Range(0, 4).Select(_ => Gate()).ToArray();
        var fillStarted = new CountdownEvent(4);
        var blockers = Enumerable.Range(0, 4).Select(i => engine.Submit(new ExecutionRequest
        {
            Id = $"fill-{i}", Kind = "verb", Lane = "verb", Priority = 100, MaxConcurrent = 4,
        }, async _ =>
        {
            fillStarted.Signal();
            await fillGates[i].Task;
            return WorkOutcome.Ok();
        })).ToList();
        Check.That(fillStarted.Wait(TimeSpan.FromSeconds(5)), "塞ぐ4件が走り出していない");

        // 待機の3件。走り出したら記録して自分の門で止まるので、
        // 1枠を取った仕事が瞬時に終わって次の1件まで拾わせることは無い
        var started = new Dictionary<string, TaskCompletionSource>
        {
            ["app.open"] = Gate(), ["media.stop"] = Gate(), ["volume.set"] = Gate(),
        };
        var release = new Dictionary<string, TaskCompletionSource>
        {
            ["app.open"] = Gate(), ["media.stop"] = Gate(), ["volume.set"] = Gate(),
        };
        Func<WorkContext, Task<WorkOutcome>> Note(string name) => async _ =>
        {
            lock (sync) order.Add(name);
            started[name].SetResult();
            await release[name].Task;
            return WorkOutcome.Ok(name);
        };

        // 投入順は開く系が先。優先順位が無ければ開いてが1枠を取る並びにしてある
        var open = engine.Submit(new ExecutionRequest
        {
            Id = "open", Kind = "verb", Lane = "verb", Priority = 100, MaxConcurrent = 4,
        }, Note("app.open"));
        var stop = engine.Submit(new ExecutionRequest
        {
            Id = "stop", Kind = "verb", Lane = "verb", Priority = 200, MaxConcurrent = 4,
        }, Note("media.stop"));
        var volume = engine.Submit(new ExecutionRequest
        {
            Id = "volume", Kind = "verb", Lane = "verb", Priority = 200, MaxConcurrent = 4,
        }, Note("volume.set"));
        Check.That(Snapshot().Length == 0, "レーンが埋まっているのに待機分が走り出した");

        // 空きを1件だけ作る。その1枠は、先に来ていた開く系ではなく停止のもの
        fillGates[0].SetResult();
        await WaitStarted(started["media.stop"].Task, "media.stop");
        Check.That(Snapshot().SequenceEqual(new[] { "media.stop" }),
            "空き1件で「止めて」以外が拾われた: " + string.Join(",", Snapshot()));

        // 停止が終わって生じた次の1枠も、開く系より先に音量へ行く
        release["media.stop"].SetResult();
        await WaitStarted(started["volume.set"].Task, "volume.set");
        Check.That(Snapshot().SequenceEqual(new[] { "media.stop", "volume.set" }),
            "2つ目の空きで「開いて」が「音量」を追い越した: " + string.Join(",", Snapshot()));

        // 急ぐ分が尽きて初めて開く系が拾われる
        release["volume.set"].SetResult();
        await WaitStarted(started["app.open"].Task, "app.open");
        Check.That(Snapshot().SequenceEqual(new[] { "media.stop", "volume.set", "app.open" }),
            "拾われた順が違う: " + string.Join(",", Snapshot()));

        release["app.open"].SetResult();
        foreach (var gate in fillGates.Skip(1)) gate.SetResult();
        await Task.WhenAll(blockers.Select(b => b.Completion)
            .Append(open.Completion).Append(stop.Completion).Append(volume.Completion));
        Check.Equal("media.stop", (await stop.Completion).Stdout, "停止の結果");
    }

    public static Task Snapshot()
    {
        var h = new Harness();
        h.Media.Current.Add(Song());
        h.Snapshot.RefreshHeld();
        var volumeReads = h.Volume.Reads;

        var snapshot = h.Snapshot.Capture();
        Check.Equal(volumeReads, h.Volume.Reads, "合言葉の瞬間に音量を取り直している");
        Check.That(h.Windows.ForegroundReads > 0, "前面だけは取り直すはず");

        var json = snapshot.ToJson();
        Check.That(!json.ContainsKey("streaming"), "状態に配信確認が残っている");

        var line = snapshot.ToLine();
        Check.That(line.StartsWith("[状態 ") && line.Contains("再生中=「作業用BGM」")
                   && line.Contains("音量45") && !line.Contains("配信="),
            "1行の形が違う: " + line);
        Check.That(ContextSnapshot.Annotate("音楽止めて", snapshot)
                .StartsWith("[音声命令] 音楽止めて\n[状態 "),
            "印と状態が付いていない");

        // 何も鳴っていないことも明示する
        var quiet = new Harness();
        quiet.Snapshot.RefreshHeld();
        var quietSnapshot = quiet.Snapshot.Capture();
        Check.That(quietSnapshot.ToJson()["media"] is null, "media は null で明示する");
        Check.That(quietSnapshot.ToLine().Contains("再生=なし") && !quietSnapshot.ToLine().Contains("配信="),
            "無いことが1行に出ていない: " + quietSnapshot.ToLine());
        return Task.CompletedTask;
    }

    public static async Task WeatherCacheFreshness()
    {
        var now = new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.FromHours(9));
        var fetches = 0;
        var failing = false;
        var h = new Harness((url, _) =>
        {
            fetches++;
            Check.That(url.Contains("api.open-meteo.com") && url.Contains("forecast_days=3"),
                "取得先が違う: " + url);
            return failing
                ? throw new HttpRequestException("つながりません")
                : Task.FromResult(Forecast);
        }, () => now);

        var first = await h.Run("""{"verb":"weather"}""");
        Check.That(first.Ok, "初回が取れていない: " + first.Error?.Message);
        Check.Equal(3, ((List<object?>)first.Data["days"]!).Count, "3日分");
        Check.Equal("大阪市", first.Data["place"], "地点");
        Check.Equal("Open-Meteo", first.Data["provider"], "出典");
        Check.That(!first.Degraded.Contains("stale_cache"), "新しいのに古いと言っている");

        now += TimeSpan.FromMinutes(10);
        await h.Run("""{"verb":"weather","args":{"when":1}}""");
        Check.Equal(1, fetches, "30分以内に取り直している");

        // 取得が転んでも古い値を時刻付きで返す。壊れた応答で潰しもしない
        now += TimeSpan.FromHours(2);
        failing = true;
        var stale = await h.Run("""{"verb":"weather"}""");
        Check.That(stale.Ok, "取得失敗で天気自体を失敗にしている");
        Check.That(stale.Degraded.Contains("stale_cache"), "古い値を新しい顔で返している");
        Check.That((int)stale.Data["cache_age_sec"]! > 3600, "cache_age_sec が違う");
        Check.That(stale.Data["fetched_at"] is string, "取った時刻が無い");

        // 台帳が正本。渡された地点を覚えて、変わったら取り直す
        failing = false;
        var before = fetches;
        var moved = await h.Run(
            """{"verb":"weather","args":{"place":"博多","latitude":33.59,"longitude":130.42}}""");
        Check.Equal("博多", moved.Data["place"], "地点を覚えていない");
        Check.That(fetches > before, "地点が変わったのに取り直していない");
        var reloaded = new WeatherCache(h.Directory, new WeatherLocation("大阪市", 34.69379, 135.50107),
            (_, _) => Task.FromResult(Forecast), () => now);
        Check.Equal("博多", reloaded.Location.Place, "再起動で地点を忘れた");
        Check.Equal("bad_args", (await h.Run("""{"verb":"weather","args":{"when":5}}""")).Status, "when の範囲");
    }

    public static async Task WarmerUnconfigured()
    {
        var h = new Harness();
        await h.Warmer.TickAsync();
        Check.Equal(0, h.Windows.WarmLaunches, "既定が空なのに何か温め始めた");
        var status = await h.Run("""{"verb":"warm.status"}""");
        Check.Equal(false, status.Data["configured"], "未設定と返していない");
        Check.Equal(0, h.Windows.WarmLaunches, "状態を聞いただけで開いた");

        var set = await h.Run("""
            {"verb":"warm.set","args":{"url":"https://example.com/music","label":"いつもの",
             "process":"chrome","title_contains":"音楽","monitor_rect":[-458,1080,600,1024]}}
            """);
        Check.That(set.Ok && set.Data["warmed"] is true, "決めたその場で温まっていない");
        Check.Equal(1, h.Windows.WarmLaunches, "起動回数");
        await h.Warmer.TickAsync(DateTimeOffset.Now + TimeSpan.FromHours(1));
        Check.Equal(1, h.Windows.WarmLaunches, "既に温まっているのに開き直した");

        // 先はディスクに残るので、再起動のたびに言い直す必要が無い
        var reloaded = new MediaWarmer(h.Directory, h.Windows);
        Check.Equal("https://example.com/music", reloaded.Target?.Url, "再起動で先を忘れた");
        var cleared = await h.Run("""{"verb":"warm.set","args":{"clear":true}}""");
        Check.Equal(false, cleared.Data["configured"], "消せていない");
        Check.Equal("bad_args",
            (await h.Run("""{"verb":"warm.set","args":{"url":"spotify:home"}}""")).Status,
            "温める先も http/https だけ");
    }

    public static async Task OpenVerbs()
    {
        var h = new Harness();
        var opened = await h.Run("""
            {"verb":"app.open","args":{"label":"Adobe Premiere Pro","path":"E:/x/Premiere.exe",
             "process":"Adobe Premiere Pro","monitor_rect":[-458,1080,600,1024]}}
            """);
        Check.That(opened.Ok && opened.Data["verified"] is true, "開く系が構造で返っていない");

        h.Windows.NextOpen = new OpenOutcome("ambiguous", "編集ソフト は 2件に当たります", new()
        {
            ["source"] = "start_menu",
            ["candidates"] = new List<object?>
            {
                new Dictionary<string, object?> { ["id"] = "start:Premiere", ["label"] = "Premiere" },
                new Dictionary<string, object?> { ["id"] = "start:Resolve", ["label"] = "Resolve" },
            },
        }, Array.Empty<string>());
        var ambiguous = await h.Run("""{"verb":"app.open","args":{"label":"編集ソフト"}}""");
        Check.Equal("ambiguous", ambiguous.Status, "割れた候補");
        Check.That(ambiguous.Data.ContainsKey("candidates"), "候補が無い");

        h.Windows.NextOpen = new OpenOutcome(null, null, new()
        {
            ["url"] = "https://example.com/", ["title"] = "", ["verified"] = false, ["placed"] = false,
        }, new[] { "open_unverified" });
        var unverified = await h.Run("""{"verb":"url.open","args":{"url":"https://example.com/"}}""");
        Check.That(unverified.Degraded.Contains("open_unverified"),
            "前面が変わっていないのに成功に見せている");
        Check.Equal("bad_args", (await h.Run("""{"verb":"window.close","args":{}}""")).Status,
            "対象の無い window.close");
    }

    public static async Task StatusHeld()
    {
        var h = new Harness();
        h.Snapshot.RefreshHeld();
        var first = await h.Run("""{"verb":"status"}""");
        Check.That(first.Ok && first.Data.ContainsKey("foreground") && !first.Data.ContainsKey("streaming"),
            "status の形がスナップショットと違う");
        var reads = h.Windows.ForegroundReads;
        await h.Run("""{"verb":"status"}""");
        Check.Equal(reads, h.Windows.ForegroundReads, "fresh でないのに採取し直している");
        await h.Run("""{"verb":"status","args":{"fresh":true}}""");
        Check.That(h.Windows.ForegroundReads > reads, "fresh で取り直していない");
    }

    /// <summary>
    /// 音量を切ったのに状態確認から音量が読める、という実機で見つけた穴。
    /// 音量だけの特別扱いにせず、切ってあるカテゴリ一般が、状態確認と
    /// 発話の1行と棚卸しと開く系の結果と古いログの全部から落ちること。
    /// </summary>
    public static async Task ScopedValuesDropEverywhere()
    {
        var h = new Harness();
        h.Media.Current.Add(Song());
        h.Snapshot.RefreshHeld();
        var snapshot = h.Snapshot.Capture();

        // 範囲がオフなら、素の形と1文字も変わらない。印も付かない
        var plain = VerbJson.Serialize(snapshot.ToJson());
        Check.Equal(plain, VerbJson.Serialize(h.Snapshot.Json(snapshot)), "オフで文脈が変わった");
        Check.That(!plain.Contains("scope_redacted"), "オフなのに印が付いている");
        var plainStatus = await h.Run("""{"verb":"status"}""");
        Check.Equal(45, plainStatus.Data["volume"], "オフでは音量がそのまま");
        Check.That(plainStatus.Data["foreground"] is not null
                   && plainStatus.Data["windows"] is not null
                   && !plainStatus.Data.ContainsKey("scope_redacted"),
            "オフで状態確認が変わった");
        Check.That(h.Snapshot.Line(snapshot).Contains("音量45"), "オフの1行");

        // 採取した後で絞る。保持分が古くても、出す瞬間の設定で落ちる
        h.Disabled.UnionWith(new[] { ScopedValues.Volume, ScopedValues.Media });
        var status = await h.Run("""{"verb":"status"}""");
        Check.That(status.Ok, "status 自体は通るはず");
        Check.That(status.Data["volume"] is null && status.Data["muted"] is null
                   && status.Data["media"] is null,
            "切ってある値が状態確認に残っている: " + VerbJson.Serialize(status.Data));
        // 前面とモニターと窓は「状態と一覧」の値なので、切れていない限り残る
        Check.That(status.Data["foreground"] is not null && status.Data["monitors"] is not null
                   && status.Data["windows"] is not null && !status.Data.ContainsKey("streaming"),
            "切っていない文脈まで落としている");
        var redacted = ScopedValues.RedactedCategories(status.Data);
        Check.That(redacted.SetEquals(new[] { "volume", "media" }),
            "落とした印が無いか余分: " + string.Join(",", redacted));
        var marker = ((List<object?>)status.Data["scope_redacted"]!)
            .OfType<Dictionary<string, object?>>()
            .First(i => (string?)i["category"] == "volume");
        Check.That(((string)marker["note"]!).Contains("触ってよい範囲")
                   && ((List<object?>)marker["fields"]!).Contains("volume"),
            "印から理由が読めない");

        // 発話に添える1行と中継の context_json は同じ口
        var line = h.Snapshot.Line(snapshot);
        Check.That(line.Contains("音量=範囲外") && line.Contains("再生=範囲外")
                   && !line.Contains("音量45") && !line.Contains("作業用BGM")
                   && line.Contains("前面=chrome"),
            "1行から漏れている: " + line);
        Check.That(h.Snapshot.Json(snapshot)["volume"] is null, "context_json から漏れている");

        // 棚卸しの今の音量も同じ表で落ちる
        var inventory = await h.Run("""{"verb":"inventory.collect"}""");
        Check.That(inventory.Data["current_volume"] is null
                   && ScopedValues.RedactedCategories(inventory.Data).Contains("volume")
                   && inventory.Data["monitors"] is not null,
            "棚卸しから音量が漏れている");

        // 状態と一覧を切ると、開く系の結果に付く前面と温めの窓の題名が落ちる。
        // 頼んだ相手そのものの題名は操作の結果なので残る
        h.Disabled.Clear();
        h.Disabled.Add(ScopedValues.Status);
        h.Windows.NextOpen = new OpenOutcome(null, null, new()
        {
            ["url"] = "https://example.com/", ["title"] = "ページ", ["process"] = "chrome",
            ["foreground"] = h.Windows.Front.ToJson(), ["verified"] = true,
        }, Array.Empty<string>());
        var opened = await h.Run("""{"verb":"url.open","args":{"url":"https://example.com/"}}""");
        Check.That(opened.Data["foreground"] is null && (string?)opened.Data["title"] == "ページ",
            "開く系から前面が漏れているか、相手の題名まで落としている");
        var statusLine = h.Snapshot.Line(snapshot);
        Check.That(statusLine.Contains("前面=範囲外")
                   && !statusLine.Contains("YouTube") && statusLine.Contains("音量45"),
            "状態を切った1行: " + statusLine);

        // 絞る前に書かれたログ行。JSON の入れ子と状態の1行の両方を伏せる
        var old = """{"verb_result":{"data":{"volume":76,"muted":false,"foreground":{"title":"動画 - YouTube","pid":1},"media":{"title":"曲"},"windows":[{"title":"窓"}],"title":"ページ","fg_title":"動画"}}}"""
                  + "\n[状態 10:00 前面=chrome「動画の題名 - YouTube」 再生中=「作業用BGM」(chrome) 音量76]";
        var scrubbed = ScopedValues.RedactText(old,
            new HashSet<string> { ScopedValues.Volume, ScopedValues.Media, ScopedValues.Status });
        foreach (var secret in new[] { "76", "YouTube", "作業用BGM", "曲", "\"窓\"" })
            Check.That(!scrubbed.Contains(secret), $"古いログから {secret} が漏れている: {scrubbed}");
        Check.That(scrubbed.Contains("ページ") && scrubbed.Contains("音量=範囲外")
                   && scrubbed.Contains("\"volume\":null"),
            "伏せすぎか印が無い: " + scrubbed);
        Check.Equal(old, ScopedValues.RedactText(old, new HashSet<string>()),
            "オフでログが変わった");
    }

    /// <summary>
    /// 出口の棚卸しで残っていた分。エンジンが動詞そのものを断る回でも、
    /// 値の側はここで落としておく。判定が1か所に寄っている分、そちらが
    /// 変わったときに値だけ素通りする形にしたくないためだ。
    /// </summary>
    public static async Task ScopedValuesRemainingExits()
    {
        var h = new Harness();
        h.Media.Current.Add(Song());
        h.Windows.WarmPresent = true;
        await h.Run("""
            {"verb":"warm.set","args":{"url":"https://example.com/music","label":"いつもの",
             "process":"chrome","title_contains":"音楽"}}
            """);
        h.Snapshot.RefreshHeld();
        var snapshot = h.Snapshot.Capture();
        h.Disabled.UnionWith(new[] { ScopedValues.Volume, ScopedValues.Media, ScopedValues.Status });

        // ルーチンは手ごとに落とす。最上位へ写した steps と、人の読む
        // 1行にも残らないことまで見る（写しは漏れの常連だ）
        var steps = await h.Run("""
            {"steps":[{"verb":"status"},{"verb":"inventory.collect"},{"verb":"media.now"}]}
            """);
        var stepsJson = VerbJson.Serialize(steps.ToJson());
        foreach (var secret in new[] { "作業用BGM", "動画の題名", "\"volume\":45",
                                       "\"current_volume\":45", "DISPLAY1" })
            Check.That(!stepsJson.Contains(secret), $"ルーチンから {secret} が漏れている: {stepsJson}");
        Check.That(stepsJson.Contains("scope_redacted"), "ルーチンに落とした印が無い");
        Check.That(!steps.HumanLine().Contains("45"), "人の読む1行から音量が漏れている");

        // 一覧と再生の生の出口
        var windows = await h.Run("""{"verb":"window.list"}""");
        Check.That(windows.Data["windows"] is null
                   && ScopedValues.RedactedCategories(windows.Data).Contains("status"),
            "窓の一覧が残っている");
        var now = await h.Run("""{"verb":"media.now"}""");
        Check.That(now.Data["sessions"] is null && !now.HumanLine().Contains("作業用BGM"),
            "再生のセッションが残っている");
        // 音量の動詞そのもの。データも1行も数字を言わない
        var volume = await h.Run("""{"verb":"volume.get"}""");
        Check.That(volume.Data["volume"] is null && volume.Data["muted"] is null
                   && !volume.HumanLine().Contains("45"),
            "音量の結果か1行から漏れている: " + volume.HumanLine());

        // 温めの窓の題名は再生でも窓でもあるので、どちらを切っても落ちる。
        // 温める先の設定そのものは観測した値ではないので残る
        var warm = await h.Run("""{"verb":"warm.status"}""");
        Check.That(warm.Data["window_title"] is null && warm.Data["target"] is not null,
            "温めの題名が残っているか、設定まで落としている");
        h.Disabled.Clear(); h.Disabled.Add(ScopedValues.Media);
        Check.That((await h.Run("""{"verb":"warm.status"}""")).Data["window_title"] is null,
            "再生だけ切った回に温めの題名が残る");
        h.Disabled.Clear(); h.Disabled.Add(ScopedValues.Status);
        Check.That((await h.Run("""{"verb":"warm.status"}""")).Data["window_title"] is null,
            "状態だけ切った回に温めの題名が残る");
        h.Disabled.Clear();
        Check.That((await h.Run("""{"verb":"warm.status"}""")).Data["window_title"] is "音楽",
            "オフでは温めの題名がそのまま");

        // ハートビートの前面の題名。実物は切ってある回に null を書いて
        // 中継の古い題名も消す形で、表にも入っていることを固める
        var heartbeat = ScopedValues.Redact(
            new() { ["fg_title"] = "動画の題名", ["admin_mode"] = false },
            new HashSet<string> { ScopedValues.Status });
        Check.That(heartbeat["fg_title"] is null && heartbeat["admin_mode"] is false,
            "ハートビートの題名が表に無い");

        // 天気と音声の設定は状態確認にそもそも入っていない。後で足した
        // 人がここで気づけるように、入っていないこと自体を固める
        h.Disabled.UnionWith(new[] { ScopedValues.Weather, ScopedValues.Voice });
        var plain = VerbJson.Serialize(h.Snapshot.Json(snapshot));
        Check.That(!plain.Contains("weather") && !plain.Contains("endpointing")
                   && !plain.Contains("sensitivity") && !plain.Contains("scale"),
            "状態確認に天気か音声の設定が増えている。ScopedValues の表にも足すこと: " + plain);

        // 古いログの残りの形。消音の表記、再生が無い回、一時停止、
        // 配列の中、温めの題名まで
        var old = """{"sessions":[{"title":"作業用BGM"}],"current_volume":76,"muted_before":true,"monitors":[{"device":"DISPLAY9"}],"window_title":"音楽の窓","fg_title":"動画の題名","foreground_rect":[0,0,1,1],"title":"ページ"}"""
                  + "\n[状態 10:00 前面=chrome「動画の題名」 一時停止=「作業用BGM」(chrome) 音量76(消音)]"
                  + "\n[状態 10:01 再生=なし 音量76]"
                  + "\n[状態 10:02 再生=不明]";
        var scrubbed = ScopedValues.RedactText(old,
            new HashSet<string> { ScopedValues.Volume, ScopedValues.Media, ScopedValues.Status });
        foreach (var secret in new[] { "作業用BGM", "76", "DISPLAY9", "音楽の窓", "動画の題名",
                                       "再生=なし", "再生=不明", "(消音)" })
            Check.That(!scrubbed.Contains(secret), $"古いログから {secret} が漏れている: {scrubbed}");
        Check.That(scrubbed.Contains("ページ") && scrubbed.Contains("再生=範囲外"),
            "伏せすぎか印が無い: " + scrubbed);

        // 発話へ添える本文も同じ口
        h.Disabled.Clear();
        h.Disabled.UnionWith(new[] { ScopedValues.Volume, ScopedValues.Media, ScopedValues.Status });
        var annotated = ContextSnapshot.Annotate("止めて", snapshot, h.Disabled);
        Check.That(!annotated.Contains("作業用BGM") && !annotated.Contains("音量45")
                   && annotated.Contains("範囲外"),
            "発話に添える状態から漏れている: " + annotated);
    }

    public static async Task Apps()
    {
        var h = new Harness();
        var list = await h.Run("""{"verb":"app.list"}""");
        Check.That(list.Ok, "app.list が通っていない");
        Check.Equal(2, list.Data["count"], "アプリ数");
        Check.Equal("start_menu", list.Data["source"], "台帳の材料の出どころ");

        // 台帳に登録済みのショートカットは、作業フォルダとプロセス名つきで
        // そのまま渡る。既定では二重に起こさず前面化する
        var open = await h.Run(
            """{"verb":"app.open","args":{"path":"C:\\ProgramData\\Start\\Game.lnk","label":"Game","process":"game","cwd":"C:\\Games","wait_sec":8}}""");
        Check.That(open.Ok, "app.open が通っていない: " + open.HumanLine());
        Check.Equal(@"C:\Games", h.Windows.LastApp!.WorkingDirectory, "作業フォルダが渡る");
        Check.That(!h.Windows.LastApp.New, "既定では二重に起こさない");
        await h.Run("""{"verb":"app.open","args":{"path":"C:\\x.exe","new":true}}""");
        Check.That(h.Windows.LastApp!.New, "new で開き直す");

        // 検証できていない回の1行は、前面の名前を頼まれた相手にしない
        var unverified = VerbResult.Success("url.open", new()
        {
            ["url"] = "https://example.com/x", ["title"] = "Streamlabs Desktop",
            ["verified"] = false,
        }, new[] { "open_unverified" }).HumanLine();
        Check.That(!unverified.Contains("Streamlabs") && !unverified.Contains("example.com")
                   && unverified.Contains("窓が見つかりませんでした"), "未検証の1行: " + unverified);
        var verified = VerbResult.Success("url.open", new()
            { ["url"] = "https://example.com/", ["title"] = "ページ", ["verified"] = true }).HumanLine();
        Check.That(verified.StartsWith("開きました") && !verified.Contains("ページ"), "成功は一言だけ: " + verified);
        var appUnverified = VerbResult.Success("app.open", new()
        {
            ["label"] = "編集", ["title"] = "前面", ["already_running"] = false,
            ["verified"] = false,
        }, new[] { "open_unverified" }).HumanLine();
        Check.That(appUnverified.Contains("窓が見つかりませんでした"),
            "アプリ未検証の1行: " + appUnverified);
        var focus = VerbResult.Success("window.focus", new() { ["title"] = "文書" },
            new[] { "foreground_denied" }).HumanLine();
        Check.That(focus.Contains("前に出せませんでした"), "前面化できなかった回: " + focus);
        var media = VerbResult.Success("media.stop", new() { ["title"] = "曲" },
            new[] { "result_unverified" }).HumanLine();
        Check.That(media.Contains("分かりませんでした") && !media.Contains("止めました"),
            "メディアキー未検証: " + media);

        // タイルの動詞はもう無い
        var tile = await h.Run("""{"verb":"tile.list"}""");
        Check.Equal("unknown_verb", tile.Status, "tile.list が残っている");
    }

    public static Task EndpointingMatchesPython()
    {
        // 期待値は setup/voice/endpointing.py を実際に回した出力。式が
        // 2か所にある以上、片方だけ直して食い違うのが一番困るので数値で縛る
        var d = EndpointingConfig.Defaults;
        foreach (var (sec, text, ms, kind) in new (double, string, int, string)[]
        {
            (1.5, "ミューズ 音楽 を 止め て", 600, "weak"),      // 短い命令の「て」は数えない
            (5.2, "どう なった か わかる", 950, "neutral"),      // 疑問は中立
            (3.3, "さっき の 動画 の 字幕 な ん だ けど", 1850, "strong"),
            (9.1, "週末 は 大会 と 重なる から", 2100, "strong"),
            (11.5, "考え て おい て", 1550, "weak"),
            (2.0, "音楽 を 止めて ください", 500, "complete"),
            (6.0, "えっと", 1650, "filler"),
            (1.5, "", 600, "none"),                              // 語尾が無ければ長さだけ
        })
        {
            var w = d.WaitMs(sec, text);
            Check.Equal(ms, w.Ms, $"{sec}秒「{text}」の待ち");
            Check.Equal(kind, w.TailKind, $"「{text}」の語尾");
        }
        Check.Equal("strong", d.ClassifyTail("さっき の 動画 は").Kind, "独立した助詞");
        Check.That((d with { Scale = 1.8 }).WaitMs(30, "から").Ms <= 2600, "上限");
        Check.That((d with { Scale = 0.6 }).WaitMs(1, "ください").Ms >= 450, "下限");

        // do.py voice.wait が置く形。個々のミリ秒まで展開済みで、倍率は入っている
        var parsed = EndpointingConfig.Parse(
            """{"schema":1,"base_short_ms":600,"scale":1.25,"vad_hangover_ms":150,"tails":{"strong":["けど"]}}""");
        Check.Equal(1.25, parsed.Scale, "倍率");
        Check.Equal(750, parsed.WaitMs(1.5, "音楽 を 止め て").Ms, "倍率が効いていない");
        Check.Equal(950, parsed.BaseMidMs, "欠けた項目は既定値で埋まる");
        Check.Equal(600, EndpointingConfig.Parse("これはJSONではない").BaseShortMs, "壊れた設定");
        Check.Equal(600, EndpointingConfig.Parse("""{"schema":9,"base_short_ms":10}""").BaseShortMs,
            "知らない schema");
        Check.Equal(1.8, EndpointingConfig.Parse("""{"schema":1,"scale":99}""").Scale, "手直しの暴れ");

        // 発話のたびに更新時刻を見る。置き換えたら次の Current で新しい値になる
        var dir = Directory.CreateTempSubdirectory("endpointing-").FullName;
        try
        {
            var loader = new EndpointingConfigLoader(dir);
            Check.Equal(1.0, loader.Current().Scale, "ファイルが無ければ既定値");
            File.WriteAllText(loader.Path, """{"schema":1,"scale":1.25}""");
            Check.Equal(1.25, loader.Current().Scale, "置いたら読み直す");
            File.WriteAllText(loader.Path, """{"schema":1,"scale":0.8}""");
            File.SetLastWriteTimeUtc(loader.Path, DateTime.UtcNow.AddSeconds(2));
            Check.Equal(0.8, loader.Current().Scale, "更新時刻が変わったら読み直す");
        }
        finally { Directory.Delete(dir, recursive: true); }
        return Task.CompletedTask;
    }

    public static async Task VoiceWaitVerb()
    {
        // 中身は setup/voice/endpointing.py の render_config(1.25) そのもの。
        // 手で組み立てた config で通っても、本物の送信が通る証拠にはならない
        const string config = """
            {"schema": 1, "base_short_ms": 600, "short_under_sec": 3.0, "base_mid_ms": 950, "mid_under_sec": 7.0, "base_long_ms": 1200, "strong_continuation_ms": 900, "weak_continuation_ms": 350, "filler_ms": 700, "complete_ms": -100, "min_ms": 450, "max_ms": 2600, "scale": 1.25, "scale_min": 0.6, "scale_max": 1.8, "scale_step": 1.25, "no_speech_timeout_ms": 4000, "max_utterance_sec": 90, "tail_recheck_ms": 100, "vad_hangover_ms": 150, "tails": {"strong": ["けど", "けれど", "けども", "から", "ので", "のに", "たら", "れば", "ながら", "たり", "つつ", "というか", "っていうか", "とか", "やら"], "particle": ["は", "が", "を", "に", "へ", "も", "と", "の", "で"], "weak": ["て", "し", "てて", "って"], "filler": ["えっと", "えーと", "ええと", "あの", "あのー", "うーん", "うん", "まあ", "その", "なんか", "えー", "あー"], "complete": ["ください", "お願いします", "お願い", "です", "ます", "だよ", "ね", "よ", "かね", "かな"]}, "_note": "Muse 側の台帳 defaults.voice.wait_scale から生成。"}
            """;
        static string Payload(string cfg) =>
            "{\"verb\":\"voice.wait\",\"args\":{\"config\":" + cfg + "}}";

        var h = new Harness();
        var loader = new EndpointingConfigLoader(h.Directory);
        Check.That(VerbDispatcher.TryReadVerbs(Payload(config), out var verbs)
                   && verbs.Single() == "voice.wait", "voice.wait が知っている動詞に入っていない");

        // config 無しは問い合わせ。ファイルが無いときの1.0は組み込みの既定値
        var before = await h.Run("""{"verb":"voice.wait","args":{}}""");
        Check.That(before.Ok, "問い合わせが通っていない: " + before.HumanLine());
        Check.Equal(false, before.Data["written"], "問い合わせで書いている");
        Check.Equal(false, before.Data["config_exists"], "無いファイルを有ることにしている");
        Check.Equal(1.0, before.Data["scale"], "既定の倍率");
        Check.Equal(600, loader.Current().WaitMs(1.5, "音楽 を 止め て").Ms, "置く前の待ち");

        // パスを添えても、書く場所はアプリの voice フォルダから動かない
        var elsewhere = Path.Combine(Path.GetTempPath(), "voice-wait-elsewhere-" + Guid.NewGuid().ToString("N") + ".json");
        var written = await h.Run("{\"verb\":\"voice.wait\",\"args\":{\"path\":"
            + System.Text.Json.JsonSerializer.Serialize(elsewhere) + ",\"config\":" + config + "}}");
        Check.That(written.Ok, "voice.wait が通っていない: " + written.HumanLine());
        Check.Equal(true, written.Data["written"], "書いたこと");
        Check.Equal(1.25, written.Data["scale"], "書けた倍率");
        var examples = (Dictionary<string, object?>)written.Data["wait_ms_examples"]!;
        Check.Equal(750, examples["短い命令"], "代表例（短い命令）");
        Check.Equal(2312, examples["けどで止まる"], "代表例（けどで止まる）");
        Check.That(!File.Exists(elsewhere), "引数のパスへ書いている");
        Check.That(!System.IO.Directory.GetFiles(h.Directory, "*.tmp-*").Any(),
            "一時ファイルが残っている");

        // 消費者が見る読み手そのもので確かめる。発話のたびに更新時刻を
        // 見るので、置いた直後の一言からこの待ちになる
        var loaded = loader.Current();
        Check.Equal(1.25, loaded.Scale, "読み手が倍率を拾っていない");
        Check.Equal(750, loaded.WaitMs(1.5, "音楽 を 止め て").Ms, "待ちが変わっていない");
        Check.Equal(2312, loaded.WaitMs(3.3, "字幕 な ん だ けど").Ms, "語尾つきの待ち");

        // 壊れた config は弾いて、今効いているファイルを1文字も変えない。
        // 読み手は壊れたファイルでは既定値へ落ちるので、書いたら黙って消える
        var placed = File.ReadAllText(loader.Path);
        foreach (var (bad, what) in new (string, string)[]
        {
            ("""{"schema":1,"scale":1.5}""", "項目の欠け"),
            (config.Replace("\"schema\": 1", "\"schema\": 9"), "知らない schema"),
            (config.Replace("\"base_short_ms\": 600", "\"base_short_ms\": \"600\""), "数値でない値"),
            // scale_min / scale_max ごと広げた倍率50。読み手の寄せはこの2つを
            // 信じるので、検証の側に上限と下限が無いとすり抜ける
            (config.Replace("\"scale\": 1.25", "\"scale\": 50")
                   .Replace("\"scale_min\": 0.6", "\"scale_min\": 0.1")
                   .Replace("\"scale_max\": 1.8", "\"scale_max\": 99"), "暴れた倍率"),
            (config.Replace("\"min_ms\": 450", "\"min_ms\": 3000"), "下限が上限より大きい"),
            (config.Replace("\"short_under_sec\": 3.0", "\"short_under_sec\": 9.0"), "長さの段が逆"),
            (config.Replace("\"strong\": [\"けど\"", "\"strong\": [123"), "語尾が文字列でない"),
            ("\"これは config ではない\"", "オブジェクトでない"),
        })
        {
            var r = await h.Run(Payload(bad));
            Check.Equal("bad_args", r.Status, $"{what} を受け付けている");
            Check.Equal(placed, File.ReadAllText(loader.Path), $"{what} で今のファイルが変わった");
            Check.Equal(1.25, r.Data["scale"], $"{what} のときに今の値を返していない");
        }

        // 置き直し（sync）も、倍率を変えた置き直しも同じ経路
        var again = await h.Run(Payload(config.Replace("\"scale\": 1.25", "\"scale\": 0.8")));
        Check.That(again.Ok, "置き直しが通っていない: " + again.HumanLine());
        Check.Equal(0.8, again.Data["scale"], "置き直した倍率");
        File.SetLastWriteTimeUtc(loader.Path, DateTime.UtcNow.AddSeconds(2));
        Check.Equal(480, loader.Current().WaitMs(1.5, "音楽 を 止め て").Ms,
            "置き直しを読み手が拾っていない");
        var now = await h.Run("""{"verb":"voice.wait","args":{}}""");
        Check.Equal(true, now.Data["config_exists"], "ファイルが有ること");
        Check.Equal(0.8, now.Data["scale"], "今の値");
    }
}
