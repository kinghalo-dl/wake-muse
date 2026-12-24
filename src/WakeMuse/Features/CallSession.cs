using System.Text.Json;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 通話の始まりから終わりまで。見えている左は通話でも触らず、右の
/// 通話専用（CallPage）が受ける。面の開閉は状態（PaneOpen）で伝えて、
/// 割り振りと動きは窓（MainWindow.Layout.cs）が決める。
/// 終わらせる出口は EndAsync の1つだけで、手動も call.end もここを通る。
/// </summary>
internal sealed class CallSession(FeatureContext f)
{
    public bool Active { get; private set; }
    public bool Starting { get; private set; }
    public bool Busy => Active || Starting;
    /// <summary>通話の面を出しているか。開始の瞬間から終わり始めまで。</summary>
    public bool PaneOpen { get; private set; }
    /// <summary>公式側のミュート。読めない回は null。</summary>
    public bool? Muted => _muted;
    /// <summary>終了ボタンが特定できず、画面側がカード表示に留めている回。</summary>
    public bool CardFallback => _cardFallback;

    // 公式側でミュートしているか。分からない回は null で、その回は
    // 斜線を出さない（取れない状態をそれらしく見せない）
    bool? _muted;
    // 終了ボタンを押した時刻と押し直しの回数。押したのに公式側の
    // 後始末が固まった回に、監視が押し直しと最終判断をするため
    long _endRequestedAt; int _endRetries;
    // 今の通話（と開始中）の相手。前面で見ていたチャットか通話用かは
    // CallRouting が決め、電話ボタンの門もここを見る。通話用IDを
    // 直接見ると、見ていたチャットでの通話が門で弾かれる
    string _chatId = "", _chatUrl = "";
    long _t0;
    // 覆いの猶予を過ぎてカード表示で確定した通話。窓を引っ張った回や
    // チャットを開き直した回の apply でアバターへ化けないように、
    // 通話の間は ScriptAsync の口でカード表示へ寄せる
    bool _cardLocked;
    string _timing = "";
    bool _avatarTimed;
    long _showMs, _ensureMs, _waitChatMs, _readyMs, _armedMs, _phoneMs, _phoneWaitMs;
    long _cardMs, _avatarMs, _revealMs, _coverMs;
    int _reloadCount, _phoneScans;
    string _standby = "", _reloadWhy = "", _revealReason = "", _traySnap = "";
    string _source = "", _targetName = "";
    double _scriptSumMs, _scriptMaxMs;
    int _scriptN, _scriptBytes;
    int _watchGeneration;
    bool _cardFallback;
    int _cardFallbackPolls;

    /// <summary>call.end の道具が叩かれたときの出口。手動で切る分と同じ EndAsync を通る。</summary>
    public void AttachCallEnder() => VoiceRuntime.AttachCallEnder(() => f.Ui.RunTaskAsync(async () =>
    {
        if (!Active) return;
        await EndAsync("verb");
    }));

    void OpenPane() => SetPane(true);

    void ClosePane()
    {
        if (PaneOpen) SetPane(false);
    }

    // 合図は同期で届く。終わりは、ページ側で通話を切る前に畳み始める必要がある
    void SetPane(bool open)
    {
        PaneOpen = open;
        _cardFallback = false;
        _cardFallbackPolls = 0;
        f.Raise(AppPart.CallPane);
    }

    /// <summary>
    /// 覆いの下で遷移して、入力欄と電話ボタンが描けるまで待つ。
    /// 失敗（503 等）は NavigationCompleted の合図でその場で読み直し、
    /// 何も返ってこない回だけ6秒で見切って読み直す。前の作りは400ms
    /// ごとの探査と7秒タイマーだけで、探査のJS自体が遷移の間に
    /// ぶら下がると、失敗に気づくのがさらに遅れていた。
    /// </summary>
    async Task<bool> NavigateAndWaitAsync(string url, string chatId, int gen, int seconds,
        bool timedReload = true)
    {
        await f.CallPage.CoverAsync();
        f.CallPage.BeginNav(url);
        f.CallPage.Core!.Navigate(url);
        var ok = await WaitForChatAsync(chatId, gen, seconds, url, timedReload);
        if (gen == f.CallPage.NavGeneration && !Busy) f.CallPage.EndNav();
        return ok;
    }

    async Task<bool> WaitForChatAsync(string chatId, int gen, int seconds, string retryUrl = "",
        bool timedReload = true)
    {
        var t0 = Environment.TickCount64;
        var deadline = t0 + seconds * 1000L;
        var lastTry = t0;
        var retries = 0;
        var why = "";
        while (Environment.TickCount64 < deadline)
        {
            if (gen != f.CallPage.NavGeneration)
            {
                NoteWait(t0, retries, why);
                return false;   // 新しい遷移が引き取った
            }
            var p = await ProbeWithTimeoutAsync();
            if (p is not null && ChatUrl.MatchesChat(p.Url, chatId)
                && p.Composer && p.Phone)
            {
                NoteWait(t0, retries, why);
                return true;
            }
            if (retryUrl.Length > 0 && timedReload
                && CallReadyPolicy.ShouldReload(Environment.TickCount64 - t0, retries, f.CallPage.NavFailed))
            {
                retries++; lastTry = Environment.TickCount64; f.CallPage.ClearNavFailed();
                why = f.CallPage.NavFailed ? "nav-failed" : "not-drawn";
                Log.Write($"chat not drawn yet, reloading ({retries}) why={why} waitedMs={Environment.TickCount64 - t0}");
                try { f.CallPage.Core!.Navigate(retryUrl); } catch { }
            }
            await Task.Delay(150);
        }
        NoteWait(t0, retries, why);
        return false;
    }

    void NoteWait(long t0, int retries, string why)
    {
        _waitChatMs = Environment.TickCount64 - t0;
        _reloadCount = retries;
        _reloadWhy = why;
    }

    /// <summary>遷移の間に探査のJSがぶら下がっても、待ちの側は進める。</summary>
    async Task<Probe?> ProbeWithTimeoutAsync()
    {
        var task = ScriptAsync("probe");
        return await Task.WhenAny(task, Task.Delay(900)) == task ? await task : null;
    }
    internal sealed record Probe(bool Card, string Diag, string Url, bool Phone, bool Composer,
        bool? CallMuted = null, string Presented = "", bool PresentedOk = false,
        string Summary = "", bool? MediaLive = null, string EndSearch = "");

    /// <summary>押す直前の探索結果を残す。失敗しても通話開始は止めない。</summary>
    async Task LogPhoneSearchAsync()
    {
        try
        {
            foreach (var line in PhoneSearchLog.Format("left", await f.Chat.PhoneSearchJsonAsync()))
                Log.Write(line);
            var core = f.CallPage.Core;
            var json = "";
            if (core is not null)
            {
                var raw = await core.ExecuteScriptAsync(CallScript.Build(
                    f.Defs.Json, "phone-log", 1, f.S.Muted, Active || Starting,
                    _chatId.Length > 0 ? _chatId : f.S.CallChatId.Trim()));
                json = JsonSerializer.Deserialize<string>(raw) ?? "";
            }
            foreach (var line in PhoneSearchLog.Format("right", json))
                Log.Write(line);
        }
        catch (Exception ex) { Log.Write("phone search failed: " + ex.Message); }
    }

    /// <summary>通話スクリプトは右の通話専用でだけ走る。</summary>
    public async Task<Probe> ScriptAsync(string action)
    {
        if (f.CallPage.Core is not { } core) return new Probe(false, "call web not ready", "", false, false);
        if (action == "apply" && _cardLocked) action = "apply-card";
        try
        {
            // 右はデスクトップ幅で見せるために縮小してあるが、ページの
            // 寸法はCSSのまま変わらない。ズームを渡すと電話ボタンの
            // 大きさ判定だけが二重に効いて、36pxのボタンが落ちる
            var script = CallScript.Build(f.Defs.Json, action, 1, f.S.Muted,
                Active || Starting,
                _chatId.Length > 0 ? _chatId : f.S.CallChatId.Trim());
            _scriptBytes = script.Length;
            var raw = await core.ExecuteScriptAsync(script);
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            if (inner.Length == 0) return new Probe(false, "", "", false, false);
            using var d = JsonDocument.Parse(inner);
            var r = d.RootElement;
            bool B(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            return new Probe(B("card"),
                r.TryGetProperty("diag", out var dg) ? dg.GetString() ?? "" : "",
                r.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                B("phone"), B("composer"),
                r.TryGetProperty("callMuted", out var cm)
                    && cm.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? cm.GetBoolean() : null,
                r.TryGetProperty("presented", out var pf) ? pf.GetString() ?? "" : "",
                B("presentedOk"),
                r.TryGetProperty("summary", out var sm) ? sm.GetString() ?? "" : "",
                r.TryGetProperty("mediaLive", out var ml)
                    && ml.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? ml.GetBoolean() : null,
                r.TryGetProperty("endSearch", out var es) ? es.GetString() ?? "" : "");
        }
        catch (Exception ex) { return new Probe(false, ex.Message, "", false, false); }
    }

    /// <summary>
    /// 通話中のオーブ。公式のマイクボタンはカードと一緒に隠してあるが
    /// DOM には残っているので、JS から押す。アプリ側のミュートとは別物で、
    /// あちらは合言葉の取得を止める分だ。押せなかった回は斜線を出さない。
    /// 取れない状態をそれらしく見せるより、ログに理由が残る方がいい。
    /// </summary>
    public async Task ToggleMuteAsync()
    {
        var r = await ScriptAsync("call-mute");
        _muted = r.CallMuted;
        Log.Write("call mute: " + r.Diag);
        f.Refresh();
    }

    /// <summary>
    /// 通話を終わらせる唯一の出口。手動のボタンも、call.end の道具も
    /// ここを通る。終わりは畳む動きを先に始める。ページ側で通話を切ると
    /// アバターはその瞬間に消えるので、終わったのを見てから畳むと、
    /// 空の面が一瞬全幅で出てしまう（2026-12-22 実機で連続撮影しても
    /// 畳みの途中が1枚も無かった）。
    /// </summary>
    public async Task EndAsync(string via)
    {
        f.Window.HideCallFrame("end");
        ClosePane();
        // 隠してある公式の終了ボタンを押す分なので、拾えていたかを残す
        _endRequestedAt = Environment.TickCount64; _endRetries = 0;
        var ended = await ScriptAsync("end");
        Log.Write($"call end ({via}): " + ended.Diag);
    }

    public async Task ToggleAsync(string source)
    {
        if (Active)
        {
            await EndAsync("manual");
            return;
        }
        await StartAsync(source);
    }

    /// <returns>電話ボタンを押すところまで行けたら true。発話つきの回は、
    /// false なら呼び側が文字経路へ落とす。</returns>
    public async Task<bool> StartAsync(string source)
    {
        if (f.S.Muted) { Log.Write($"call not started ({source}): muted"); return false; }
        if (Busy) { f.Parking.ShowForCall(); return false; }
        var showFrom = Environment.TickCount64;
        var traySnap = source == "tray-call"
            ? CallStartLog.Tray(
                ChatUrl.MatchesChat(f.CallPage.Core?.Source, f.S.CallChatId.Trim()),
                f.Window.CallColumnWidth, f.Parking.Park.ToString())
            : "";
        f.Parking.ShowForCall();
        var showMs = Environment.TickCount64 - showFrom;
        if (!f.Chat.Ready) return false;
        var current = f.Chat.Url;
        // 入口で行き先が決まる（2026-12-22 夜の仕様変更）。声は通話用へ
        // 遷移してから、ボタンは今のページのまま。前面かどうかは見ない。
        var target = CallRouting.Decide(CallRouting.EntryOf(source), current, f.S.CallChatId);
        if (!target.CanStart)
        {
            f.SetVoiceStatus("通話用チャットが未設定です");
            Log.Write("call not started: call chat not set");
            return false;
        }
        // 今のページで始める回は、温かいコピーがそのチャットを持って
        // いればコピーの面で受ける（2026-12-23）。遷移もボタンの
        // 有効化も裏で済んでいるので、表の待ちが両方とも消える。
        // トレイの記録は主の面で取る決まりなので、切り替えはその後だ
        var mirrorHolds = !target.Dedicated && f.MirrorPage.Core is { } mirrorCore
            && ChatUrl.MatchesChat(mirrorCore.Source, target.ChatId);
        if (CallMirror.ChoosePage(target.Dedicated, mirrorHolds) == CallMirror.Page.Mirror)
        {
            f.SetActiveCallPage(f.MirrorPage);
            f.Window.SetCallPaneActive(true);
            Log.Write("call page: mirror (warm copy of the current chat)");
        }
        _t0 = Environment.TickCount64;
        _cardLocked = false;
        _avatarTimed = false;
        _showMs = showMs; _ensureMs = 0; _waitChatMs = 0; _readyMs = 0; _armedMs = 0;
        _phoneMs = 0; _phoneWaitMs = 0; _cardMs = 0; _avatarMs = 0; _revealMs = 0; _coverMs = 0;
        _reloadCount = 0; _phoneScans = 0;
        _standby = ""; _reloadWhy = ""; _revealReason = ""; _traySnap = traySnap;
        _source = source; _targetName = target.Dedicated ? "dedicated" : "current";
        _scriptSumMs = 0; _scriptMaxMs = 0; _scriptN = 0; _scriptBytes = 0;
        _timing = $"source={source} target={_targetName}";
        _chatId = target.ChatId;
        _chatUrl = ChatUrl.MatchesChat(current, target.ChatId)
            ? current : ChatUrl.BuildThreadUrl(f.Defs.ThreadTemplate, target.ChatId);
        // 音声入力の録音中なら、先に捨ててマイクを空ける
        if (f.Dictation.HoldsMicrophone) await f.Dictation.CancelAsync();
        Starting = true; f.Refresh(); f.NoteWakeState();
        f.Standby.Stop();
        if (!await f.CallPage.EnsureAsync()) { await AbortStartAsync(); return false; }
        _ensureMs = Environment.TickCount64 - _t0;

        // 動きは毎回同じだ。左のチャットが半分に縮んで、覆いの掛かった
        // 右が出る。右が行き先を持っている回はこのまま電話ボタンへ
        // 進み、追従が間に合っていない回だけ覆いの下で遷移を待つ。
        // ここでは左のページに触らない。隠れていた回はもう通話用で、
        // 見ていた回は見ていたチャットのままだ
        await f.CallPage.CoverAsync();
        OpenPane();
        f.Refresh();
        f.Window.ShowCallFrame(_chatUrl);
        _ = f.Chat.ShowPhoneAsync(hide: true);

        var core = f.CallPage.Core!;
        var loading = f.Standby.TakeLoading(f.CallPage);
        var hit = ChatUrl.MatchesChat(core.Source, target.ChatId);
        _standby = hit ? (loading ? "loading" : "hit") : "miss";
        _timing += hit
            ? $" standby={(loading ? "loading" : "hit")} reload=0"
            : " standby=miss reload=1";
        bool ready;
        if (hit)
        {
            // 待機の読み込みがまだ続いている回は、その読み込みを
            // そのまま引き取る。遷移し直すと最初からになる。描けて
            // いないまま長く過ぎた回だけ、受け皿の読み直しが入る
            ready = await WaitForChatAsync(target.ChatId, f.CallPage.NavGeneration, 40, _chatUrl);
        }
        else
        {
            var gen = f.CallPage.NextNavGeneration();
            ready = await NavigateAndWaitAsync(_chatUrl, target.ChatId, gen, 40);
            if (_reloadCount == 0) { _reloadCount = 1; _reloadWhy = "miss-nav"; }
            else if (_reloadWhy.Length == 0) _reloadWhy = "miss-nav";
        }
        _readyMs = Environment.TickCount64 - _t0;
        _timing += $" readyMs={_readyMs}";
        if (!ready)
        {
            Log.Write("call: chat did not become ready (login or layout changed?) " + _timing);
            await AbortStartAsync();
            return false;
        }
        // 電話ボタンの直前に、発話（あれば）と離れた声への手当てを仕込む。
        // 遷移はページの読み直しなので、遷移前に仕込んだ JS は消える
        await f.Inject.DisarmAsync();
        if (!await f.CallVoice.ArmPendingAsync())
        {
            Log.Write("call: voice arm failed, not starting the call");
            await AbortStartAsync();
            return false;
        }
        _armedMs = Environment.TickCount64 - _t0;
        _timing += $" armedMs={_armedMs}";
        await LogPhoneSearchAsync();
        var started = await ScriptAsync("start");
        var waitScan = 0;
        var waitFrom = Environment.TickCount64;
        // 一致する通話ボタンが無効なあいだは押さず、短い間隔で見直す。
        // 別ボタンを押してカードが出ないより、何も押さずに戻る方が正しい
        while (started.Diag.Contains("phone disabled"))
        {
            waitScan++;
            Log.Write(PhoneWait.Scan(waitScan, started.Diag));
            if (Environment.TickCount64 - waitFrom >= PhoneWait.TimeoutMs)
            {
                Log.Write(PhoneWait.Timeout(waitScan));
                await LogPhoneSearchAsync();
                _phoneWaitMs = Environment.TickCount64 - waitFrom;
                _phoneScans = waitScan;
                _phoneMs = Environment.TickCount64 - _t0;
                _timing += $" phoneMs={_phoneMs}";
                Log.Write($"call start ({source}): {started.Diag} definitions={f.Defs.Version} " + _timing);
                await AbortStartAsync();
                return false;
            }
            await Task.Delay(PhoneWait.IntervalMs);
            await LogPhoneSearchAsync();
            started = await ScriptAsync("start");
        }
        if (waitScan > 0 && (started.Diag.Contains("phone clicked") || started.Diag.Contains("card already")))
            Log.Write(PhoneWait.Enabled(waitScan));
        _phoneWaitMs = waitScan > 0 ? Environment.TickCount64 - waitFrom : 0;
        _phoneScans = waitScan;
        _phoneMs = Environment.TickCount64 - _t0;
        _timing += $" phoneMs={_phoneMs}";
        Log.Write($"call start ({source}): {started.Diag} definitions={f.Defs.Version} " + _timing);
        if (!started.Diag.Contains("phone clicked") && !started.Diag.Contains("card already"))
        {
            await AbortStartAsync();
            return false;
        }
        _ = WatchAsync(++_watchGeneration);
        return true;
    }

    /// <summary>通話で使った面を主へ戻す。待機の割り振りは主とコピーで固定だ。</summary>
    void RestorePrimaryPage()
    {
        if (ReferenceEquals(f.CallPage, f.PrimaryPage)) return;
        f.SetActiveCallPage(f.PrimaryPage);
        f.Window.SetCallPaneActive(false);
    }

    /// <summary>
    /// 通話が始まらなかった回。割った分を戻すだけで元の姿だ
    /// （左は今いるページのまま。次の呼び出しの仕方で決まる）。
    /// 右は覆いを掛けたまま待機へ戻す。
    /// </summary>
    async Task AbortStartAsync()
    {
        Starting = false;
        f.Window.HideCallFrame("abort");
        _endRequestedAt = 0; _endRetries = 0;
        ClosePane();
        _chatId = ""; _chatUrl = "";
        f.CallPage.EndNav();
        RestorePrimaryPage();
        await f.Chat.ShowPhoneAsync(hide: false);
        f.Refresh(); f.NoteWakeState();
        f.Standby.Schedule(Standby.FollowDelayMs, "after-abort");
    }

    async Task WatchAsync(int gen, int restarts = 0)
    {
        var gone = 0;
        // メディアが生きているのを見た後でなければ、メディア側の
        // 終了の合図は数えない（接続の途中で誤って終わらせないため）
        var sawMediaLive = false;
        var mediaGoneLogged = false;
        bool? lastMediaLive = null;
        // 終了ボタンが見えていた後で消えた回数。カードの残骸だけが
        // 残る形の後始末では、メディアと並ぶ終了の合図になる
        var sawEndOk = false; var endGone = 0;
        var lastDiag = "";
        var lastEndSearch = "";
        var endSearchPoll = 0;
        var startingSince = DateTime.UtcNow;
        // 覆いを外すのは、カードが出た瞬間ではなく、アバターだけの形に
        // なっていることを画面側が確かめた瞬間だ（規則は CallReveal）。
        // アバターが見つからない回と終了ボタンが特定できない回は画面側が
        // 公式カードへ落とすので、カードの出現で外すと、その姿が次の
        // apply まで見えてしまう。猶予を過ぎたらカード表示で確定させて
        // から外す。判定も切り替わりも覆いの下で済む
        long cardSince = 0;
        var revealed = false;
        try
        {
        while (gen == _watchGeneration && Busy)
        {
            var scriptFrom = Environment.TickCount64;
            var r = await ScriptAsync("apply");
            var scriptMs = Environment.TickCount64 - scriptFrom;
            _scriptSumMs += scriptMs; _scriptN++;
            if (scriptMs > _scriptMaxMs) _scriptMaxMs = scriptMs;
            if (r.Card)
            {
                // メディアの値は変わったときだけ残す。前回の直しは
                // 値がログのどこにも出ず、実機で true に張り付いて
                // いたこと自体が見えなかった
                if (r.MediaLive != lastMediaLive)
                {
                    Log.Write($"call media live={r.MediaLive?.ToString() ?? "null"}"
                        + $" sawLive={sawMediaLive} diagTrack="
                        + (r.Diag.Contains("track=ended") ? "ended"
                           : r.Diag.Contains("track=live") ? "live" : "-"));
                    lastMediaLive = r.MediaLive;
                }
                // カードのDOMが残ったまま公式側の通話だけ終わる回が
                // ある（2026-12-22 実機: end を押して track=ended に
                // なってもカードが消えず、終了が検出できなかった）。
                // メディアの終了も終了の合図として数える。カードが
                // 消えた場合と同じく2回続いたら終わりとみなす
                if (r.MediaLive == true) { sawMediaLive = true; gone = 0; }
                else if (Active && sawMediaLive && r.MediaLive == false)
                {
                    if (!mediaGoneLogged)
                    {
                        mediaGoneLogged = true;
                        Log.Write("call gone signal: media ended but card remains");
                    }
                    if (++gone >= 2) { await OnEndedAsync(); return; }
                }
                else gone = 0;
                // 終了ボタンが一度見えた後で消えたのも、後始末が
                // 進んだ合図として数える。アバター表示で end=ok が
                // 続いていた回だけが対象で、開始直後の end=none
                // （特定できていないだけ）は数えない
                if (r.Diag.Contains("end=ok")) { sawEndOk = true; endGone = 0; }
                else if (Active && sawEndOk && r.Diag.Contains("mode=avatar")
                         && r.Diag.Contains("end=none"))
                {
                    if (++endGone >= 2)
                    {
                        Log.Write("call gone signal: end button gone but card remains");
                        await OnEndedAsync(); return;
                    }
                }
                else endGone = 0;
                // 終了ボタンを押したのに何の合図も戻らない回への
                // 押し直しと最終判断。6秒で1回だけ押し直し、15秒
                // 経っても「生きている確証」が無い回だけ、こちらで
                // 終わらせる。メディアが live と言っている間は
                // 絶対に終わらせない（本当に続いている通話を切らない）
                if (Active && _endRequestedAt > 0)
                {
                    var sinceEnd = Environment.TickCount64 - _endRequestedAt;
                    if (sinceEnd >= 6000 && _endRetries == 0)
                    {
                        _endRetries = 1;
                        Log.Write($"call end retry: still active {sinceEnd}ms"
                            + $" after end click mediaLive={r.MediaLive?.ToString() ?? "null"}");
                        var again = await ScriptAsync("end");
                        Log.Write("call end retry result: " + again.Diag);
                    }
                    else if (sinceEnd >= 15000 && _endRetries >= 1 && r.MediaLive != true)
                    {
                        Log.Write("call end forced: no live evidence 15s after end click");
                        await OnEndedAsync(); return;
                    }
                }
                if (cardSince == 0) cardSince = Environment.TickCount64;
                if (r.CallMuted is { } muted && muted != _muted)
                { _muted = muted; if (Active) f.Refresh(); }
                // アバターの特定と黒背景の判定は、通話の途中で決まることがある
                // （映像が始まった直後は標本が取れない）。変わったときだけ残すと、
                // 実機で1回ログを見ればどこで落ちたか割れる
                if (Active && r.Diag != lastDiag)
                { lastDiag = r.Diag; Log.Write("call diag: " + r.Diag); }
                if (!Active)
                {
                    Active = true; Starting = false;
                    f.Voice.ResetCall(); _muted = r.CallMuted;
                    VoiceRuntime.NoteCallState(true);
                    lastDiag = r.Diag;
                    _cardMs = Environment.TickCount64 - _t0;
                    _timing += $" cardMs={_cardMs}";
                    Log.Write("call active (covered): " + r.Diag + " " + _timing);
                    f.Refresh(); f.NoteWakeState();
                }
                if (!_avatarTimed && r.Diag.Contains("mode=avatar"))
                {
                    _avatarTimed = true;
                    _avatarMs = Environment.TickCount64 - _t0;
                    Log.Write($"call timing avatarMs={_avatarMs} " + _timing);
                }
                if (!revealed)
                {
                    endSearchPoll++;
                    if (r.EndSearch != lastEndSearch)
                    {
                        lastEndSearch = r.EndSearch;
                        Log.Write(CallMeasureLog.EndSearch(endSearchPoll,
                            Environment.TickCount64 - cardSince, r.EndSearch));
                    }
                    var decision = CallReveal.Decide(r.Presented, r.PresentedOk,
                        Environment.TickCount64 - cardSince);
                    if (decision == CallReveal.Decision.Card)
                    {
                        // 猶予の上限。カード表示で確定させてから覆いを外す。
                        // この通話の間はカード表示に留める。後からアバターが
                        // 見つかって目の前で切り替わる形にはしない
                        _cardLocked = true;
                        r = await ScriptAsync("apply-card");
                        var sum = await ScriptAsync("summary");
                        Log.Write("call cover timeout, card display: " + r.Diag
                                + " " + sum.Summary);
                        StateLog.Miss("call", "avatar-form", StateLog.Snapshot());
                        _revealReason = r.Diag.Contains("no-end") || lastDiag.Contains("no-end")
                            ? "grace-timeout-no-end" : "grace-timeout";
                    }
                    if (decision != CallReveal.Decision.Hold)
                    {
                        revealed = true;
                        if (_revealReason.Length == 0)
                            _revealReason = decision == CallReveal.Decision.Avatar
                                ? (r.PresentedOk ? "avatar-ok" : "avatar")
                                : "other";
                        f.CallPage.EndNav();
                        await f.CallPage.RemoveCoverAsync();
                        f.Window.HideCallFrame("revealed");
                        _coverMs = Environment.TickCount64 - cardSince;
                        _revealMs = Environment.TickCount64 - _t0;
                        Log.Write($"call revealed {r.Presented} ok={r.PresentedOk} "
                                + $"coverMs={_coverMs} "
                                + $"revealMs={_revealMs}");
                        var callStillAt = f.Window.CallFrameShownAt;
                        var callStill = callStillAt > 0 && callStillAt >= _t0;
                        Log.Write(CallStartLog.Format(
                            source: _source, target: _targetName,
                            standby: _standby, reload: _reloadCount, reloadWhy: _reloadWhy,
                            showMs: _showMs, ensureMs: _ensureMs, waitChatMs: _waitChatMs,
                            readyMs: _readyMs, armedMs: _armedMs, phoneMs: _phoneMs,
                            phoneWaitMs: _phoneWaitMs, phoneScans: _phoneScans,
                            cardMs: _cardMs, avatarMs: _avatarMs, revealMs: _revealMs, coverMs: _coverMs,
                            revealReason: _revealReason,
                            scriptAvgMs: _scriptN > 0 ? _scriptSumMs / _scriptN : 0,
                            scriptMaxMs: _scriptMaxMs, scriptBytes: _scriptBytes,
                            tray: _traySnap,
                            still: callStill, stillMs: callStill ? callStillAt - _t0 : 0));
                        StateLog.Note("call", "active-" + r.Presented,
                            $"coverMs={Environment.TickCount64 - cardSince}");
                        f.Refresh();
                    }
                }
                // 受け皿の理由の1行は、覆いを外してから出す。覆いの下の
                // 細かい見張りで数えると、通話のたびに状態が瞬く
                if (revealed) NoteDiag(r.Diag);
            }
            else if (Active)
            {
                if (++gone >= 2) { await OnEndedAsync(); return; }
            }
            else if (DateTime.UtcNow - startingSince > TimeSpan.FromSeconds(20))
            {
                var sum = await ScriptAsync("summary");
                Log.Write("call: card never appeared " + sum.Summary);
                await AbortStartAsync();
                return;
            }
            // 覆いが掛かっている間は細かく見る。アバターの形が整ってから
            // 覆いを外すまでの遅れは、ここの周期がそのまま効く。外した
            // 後は700msの見張りに戻す
            await Task.Delay(Starting || !revealed ? 150 : 700);
        }
        }
        catch (Exception ex)
        {
            // 監視が例外で死ぬと、状態を戻す唯一の経路が消えて
            // 「通話中のまま固まる」。落とさず、少し置いて張り直す
            Log.Write("call watch error: " + ex.Message);
            if (gen == _watchGeneration && Busy && restarts < 3)
            {
                await Task.Delay(700);
                _ = WatchAsync(gen, restarts + 1);
            }
        }
    }

    async Task OnEndedAsync()
    {
        Active = false; Starting = false;
        _endRequestedAt = 0; _endRetries = 0;
        f.Voice.ResetCall(); _muted = null;
        // 通話が終わればミューズが閉じて、チャットが全幅へ戻る。
        // 窓自体は動かさない
        ClosePane();
        VoiceRuntime.NoteCallState(false);
        await ScriptAsync("off");
        f.CallPage.EndNav();
        // 右は終わった通話のチャットを持ったまま、覆いを掛けて待機へ
        // 戻る。空へ戻すと次の通話でまた読み直すことになる。待機先が
        // 違う回だけ、裏で少し置いてから移る
        await f.CallPage.CoverAsync();
        RestorePrimaryPage();
        _chatId = ""; _chatUrl = "";
        await f.Chat.ShowPhoneAsync(hide: false);
        Log.Write("call ended");
        f.Parking.ReturnAfterCall();
        f.Refresh(); f.NoteWakeState();
        f.Standby.Schedule(Standby.FollowDelayMs, "after-call");
        if (f.S.HideAfterCall) f.Window.HideToTray();
    }

    // ── 終了ボタンが特定できない回の受け皿 ───────────────────────────────
    // 判定も受け皿も画面側（CallScript）にある。終了ボタンが分からない
    // 間はアバターだけの表示へ進まず、拡げた公式カードのまま出して、
    // 特定できた次の apply で自分で進む。ここへ来るのは診断文字列の
    // mode= と end= だけなので、ここは理由を状態の1行に出すところまで
    // に留める。ここでCSSを外したり見張りを止めたりすると、画面側の
    // 復帰と喧嘩する。
    void NoteDiag(string diag)
    {
        // カードが出た直後は終了ボタンがまだ特定できていない回があり、
        // すぐ特定できる。理由の1行は3回続いた回だけ出す（見張りは
        // 700ms ごと）。通話のたびに状態が1秒だけ瞬く形にはしない
        var fallback = CallDiag.Parse(diag).CardWithoutEnd;
        _cardFallbackPolls = fallback ? _cardFallbackPolls + 1 : 0;
        var show = _cardFallbackPolls >= 3;
        if (show == _cardFallback) return;
        _cardFallback = show;
        f.Refresh();
    }
}
