using System.Text.Json;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 隠れている間に左のチャットも通話用へ移しておく分（2026-12-22 作者決定）。
/// 右の待機（Standby.cs）と対になる。右だけが通話用で
/// 待機していた形では、バックグラウンドからの通話で左が別のチャットの
/// ままで、通話の文字起こしが左に出なかった。
///
/// 呼び出しで姿が決まる。声（合言葉、合言葉に命令が続く回）と
/// トレイの「通話」は通話用のままそのまま通話が始まり、マウス
/// （トレイのアイコンと「開く」、タスクバー）とホットキーは
/// 元々開いていたページへ戻して出す。線引きは HiddenStandby にある。
///
/// 覆いは左にも掛けたままにする。開き直した瞬間に通話用チャットが
/// 一瞬見えてから元のチャットへ化ける形にはしない。戻りはまず履歴の
/// 戻る（GoBack）を試す。前の計測では640〜766msで、遷移し直しの
/// 数秒とは比べものにならない。外れた回だけ遷移し直す。
///
/// 隠れている間の遷移が503を引いた回は、元のチャットへ戻して待機する。
/// 声で呼ばれたら、そのときに覆いの下で左を移し始める（通話自体は
/// 右が受けるので、左の読み込みを通話開始は待たない）。待機のつもりが
/// 呼び出しを遅くする形にはしない。
/// </summary>
internal sealed class ChatParking(FeatureContext f)
{
    internal enum LeftPark { None, Parking, Parked, Failed, Returning }
    public LeftPark Park { get; private set; } = LeftPark.None;
    string _leftReturnUrl = "";
    // 移す直前の書きかけ。履歴で戻る回は元の文書が返ってくるので
    // 書きかけもそのままだが、URLで直接戻る回は向こうが持って
    // いなかった（2026-12-22 実機。12秒置いても空だった）。アプリ内の
    // 移動と違って、こちらはページごとの遷移のためだ。だから控えは
    // メモリにだけ持ち、戻った先が空だった回にだけ書き戻す。
    // ログにもファイルにも中身は出さない
    string _leftDraft = "";
    int _leftToken;
    bool _leftNavFailed, _leftNavOurs;

    /// <summary>左に覆いが掛かっているか。静止画を撮ってよいかの判断に使う。</summary>
    public bool Covered { get; private set; }
    // 復帰の段階ごとの時刻（2026-12-22 作者「最小化から戻る時の
    // 描写が遅い」）。窓が出た瞬間を Summon と
    // OnShownExternally で取り、戻りの完了と覆いを外した
    // 瞬間との差を1行に残す。遅いのが向こうの描画か、こちらの
    // 判定かを分けるためだ
    long _restoreT0;
    string _restoreSource = "";

    /// <summary>ログ用の短い名前。チャットのIDそのものは出さない。</summary>
    public string PageLabel(string? url) =>
        ChatUrl.MatchesChat(url, f.S.CallChatId.Trim()) && f.S.CallChatId.Trim().Length > 0
            ? "dedicated"
        : ChatUrl.ChatMark(url) == ChatUrl.MainChat ? "main"
        : ChatUrl.ExtractChatId(url) is not null ? "other" : "non-chat";

    async Task CoverLeftAsync()
    {
        Covered = true;
        try { if (f.Chat.Ready) await f.Chat.Core!.ExecuteScriptAsync(PageCover.Js(f.S)); }
        catch { /* 遷移の最中。DOMContentLoaded 側が掛け直す */ }
    }

    async Task RemoveLeftCoverAsync()
    {
        Covered = false;
        try
        {
            if (f.Chat.Ready) await f.Chat.Core!.ExecuteScriptAsync(
                PageCover.RemoveJs);
        }
        catch { /* 次の遷移で文書ごと消える */ }
    }

    /// <summary>
    /// 隠れた回だけ、左も通話用へ。右の待機と同じタイマーから呼ばれる。
    /// もう移してある回と、移し損ねて元のチャットで待機している回は
    /// そのままにする。隠れるたびに読み直しを重ねないためだ。
    /// </summary>
    public async Task ParkAsync()
    {
        if (!f.Window.Hidden || f.CallBusy || f.VoiceCommandBusy || !f.Chat.Ready) return;
        if (Park is LeftPark.Parking or LeftPark.Parked or LeftPark.Failed) return;
        var current = f.Chat.Url;
        // 入力欄は実際に読む。ルートはログイン画面でも同じURLだし、
        // 描けていないページを戻る先として覚えたくもない。書きかけの
        // 中身は見ない。向こうが持っているので、移す理由にならない
        var state = await f.Composer.ActAsync("state");
        var mark = HiddenStandby.ParkMark(f.Window.Hidden, current, f.S.CallChatId,
            f.Dictation.State, state.HasComposer && !state.Recording && !state.Pill);
        if (mark.Length == 0)
        {
            Log.Write("left park skipped: "
                + (f.Dictation.State is not (DictationState.Idle or DictationState.Failed)
                    ? $"dictation {f.Dictation.State}"
                : !state.HasComposer ? "composer not readable"
                : PageLabel(current)));
            return;
        }
        if (!f.Window.Hidden || f.Chat.Core!.Source != current) return;
        _leftReturnUrl = current;
        _leftDraft = state.Text;
        // 移す前の絵を残す。開き直した瞬間の最初のフレームになる
        await f.Window.CaptureFrameAsync("pre-park", allowHidden: true);
        // 撮っている間に窓が出た回は移さない。確かめずに進むと、戻って
        // 見ている最中のページが通話用へ化ける（2026-12-22 実機。隠れた
        // 窓の取り込みは、窓が出るまで終わらない回がある）
        if (Park != LeftPark.None) return;   // 声の呼び出しが先に移し始めた。控えは向こうの物
        if (!f.Window.Hidden || f.CallBusy || f.Chat.Core!.Source != current)
        {
            _leftReturnUrl = ""; _leftDraft = "";
            Log.Write("left park skipped: shown while preparing");
            return;
        }
        await MoveLeftToDedicatedAsync("hidden");
    }

    /// <summary>
    /// 左を通話用へ移す。隠れている間が本道で、移し損ねていた回に
    /// 声で呼ばれたときもここを通る（その回は見えている）。
    /// 描けたかの判定は隠れている間には通らない。隠れた WebView2 の
    /// ページは入力欄が「見えていない」扱いになる回があるためで
    /// （2026-12-22 実機）、失敗が返った回だけ見切り、行き先に着いて
    /// 数秒置けたら待機とみなす。
    /// </summary>
    async Task MoveLeftToDedicatedAsync(string reason)
    {
        var dedicated = f.S.CallChatId.Trim();
        if (dedicated.Length == 0 || !f.Chat.Ready) return;
        var token = ++_leftToken;
        Park = LeftPark.Parking;
        _leftNavFailed = false;
        _leftNavOurs = true;
        var url = ChatUrl.BuildThreadUrl(f.Defs.ThreadTemplate, dedicated);
        var t0 = Environment.TickCount64;
        await CoverLeftAsync();
        if (token != _leftToken) return;
        try { f.Chat.Core!.Navigate(url); }
        catch (Exception ex) { Log.Write("left park navigate: " + ex.Message); _leftNavFailed = true; }
        var arrivedAt = 0L;
        var ok = false;
        while (Environment.TickCount64 - t0 < 30000)
        {
            if (token != _leftToken) return;   // 呼び出しが引き取った
            if (_leftNavFailed) break;
            if (ChatUrl.MatchesChat(f.Chat.Core!.Source, dedicated))
            {
                if (arrivedAt == 0) arrivedAt = Environment.TickCount64;
                var s = await f.Composer.ActAsync("state");
                if (s.HasComposer) { ok = true; break; }
                if (Environment.TickCount64 - arrivedAt > 6000) { ok = true; break; }
            }
            await Task.Delay(300);
        }
        if (token != _leftToken) return;
        _leftNavOurs = false;
        Log.Write($"left park ({reason}): from={PageLabel(_leftReturnUrl)} "
                + $"ready={ok} ms={Environment.TickCount64 - t0}");
        if (ok)
        {
            Park = LeftPark.Parked;
            // 見えている回（声で呼ばれて移した回）は覆いを外して見せる。
            // 隠れている回は掛けたまま。マウスで出た瞬間に通話用が
            // 一瞬見えないためだ
            if (!f.Window.Hidden) await RemoveLeftCoverAsync();
            else await CaptureParkedFrameAsync(token);
            return;
        }
        // 503等。描けなかった待機は待機ではないので、元のチャットへ
        // 戻して待機する。声で呼ばれたらそのときに移し直す
        Park = LeftPark.Failed;
        _leftNavOurs = true;
        try { f.Chat.Core!.Navigate(_leftReturnUrl); } catch { }
        _leftNavOurs = false;
        await RemoveLeftCoverAsync();
        _ = RestoreDraftWhenDrawnAsync(token);
    }

    /// <summary>
    /// 通話の呼び出し。左が通話用で待機していれば何もせず、移し損ねて
    /// 元のチャットにいた回だけ覆いの下で移し始める。待たない。
    /// 通話は右が受けるので、左は描けたところから文字起こしを出す。
    /// </summary>
    void PrepareForCall()
    {
        if (Park == LeftPark.Failed)
        {
            Log.Write("left park: retrying under the cover for the call");
            _ = MoveLeftToDedicatedAsync("call-retry");
        }
        else if (Park == LeftPark.Parked)
            _ = RemoveLeftCoverAsync();   // 通話用そのものを見せる
        else if (Park == LeftPark.None && f.Window.Hidden && f.Chat.Ready)
            _ = MoveForCallAsync();       // 隠れてすぐで、まだ移していなかった
        // Parking の回は遷移が続いている。終わったところで覆いが外れる
    }

    async Task MoveForCallAsync()
    {
        var current = f.Chat.Url;
        var state = await f.Composer.ActAsync("state");
        if (Park != LeftPark.None || f.Chat.Url != current) return;
        if (HiddenStandby.ParkMark(true, current, f.S.CallChatId, f.Dictation.State,
                state.HasComposer).Length == 0) return;
        _leftReturnUrl = current; _leftDraft = state.Text;
        await MoveLeftToDedicatedAsync("call");
    }

    /// <summary>
    /// 通話が終わったときの左の始末。通話のために通話用へ移っていた左は、
    /// 終わったら元のページへ戻す。窓が隠れている回は戻さない（次の
    /// チャットを見る呼び出しが戻す）。
    /// </summary>
    public void ReturnAfterCall()
    {
        switch (CallInvariants.ParkAfterCallDecision(Park.ToString(), f.Window.Hidden))
        {
            case CallInvariants.ParkAfterCall.Return:
                _ = ReturnLeftAsync("after-call");
                break;
            case CallInvariants.ParkAfterCall.ClearOnly:
                Park = LeftPark.None;
                _leftReturnUrl = ""; _leftDraft = "";
                break;
        }
    }

    /// <summary>
    /// チャットを見るつもりの呼び出し。戻し始めてから出す。覆いが
    /// 掛かったままなので、出た瞬間に見えるのは覆いか、履歴で戻れた
    /// 元のチャットのどちらかだ。戻りの完了は待たない。窓が出るまでの
    /// 時間を、ページの読み込みで遅らせないためだ。
    /// </summary>
    public void Summon(string source)
    {
        _restoreT0 = Environment.TickCount64; _restoreSource = source;
        // 移していなかった回も、描き直しの間は今のページの絵を出す
        var target = _leftReturnUrl.Length > 0 ? _leftReturnUrl
            : f.Window.Hidden && f.Chat.Ready ? f.Chat.Url : "";
        if (f.Window.Hidden) _ = f.Meter.RunAsync("restore " + source, 10);
        if (!f.CallBusy && Park is LeftPark.Parked or LeftPark.Parking)
            _ = ReturnLeftAsync(source);
        else if (Park == LeftPark.Failed)
        {
            Park = LeftPark.None;   // 元のチャットのまま待機していた
            _leftReturnUrl = "";
        }
        f.Window.ShowInFront();
        // 戻る先の絵を最初のフレームで出す。裏では履歴の戻りが走っている
        if (target.Length > 0) f.Window.ShowFrame(target, source);
        Log.Write($"restore show ({source}): ms={Environment.TickCount64 - _restoreT0} left={Park}");
    }

    async Task ReturnLeftAsync(string source)
    {
        var url = _leftReturnUrl;
        var draft = _leftDraft;
        var wasParking = Park == LeftPark.Parking;
        var token = ++_leftToken;
        Park = LeftPark.Returning;
        _leftReturnUrl = ""; _leftDraft = "";
        if (!f.Chat.Ready || ChatUrl.ChatMark(url) is not { } mark) { Park = LeftPark.None; return; }
        var t0 = Environment.TickCount64;
        _leftNavFailed = false;
        _leftNavOurs = true;
        await CoverLeftAsync();
        // 履歴の戻るが効けば元の文書がそのまま返ってくる。移し途中の回は
        // 履歴が確定していないので、元のURLへ直接戻す
        var route = "navigate";
        try
        {
            if (!wasParking && f.Chat.Core!.CanGoBack)
            {
                route = "back";
                f.Chat.Core!.GoBack();
            }
            else
            {
                Log.Write($"left return: navigate because {(wasParking ? "still parking" : "no history")}");
                f.Chat.Core!.Navigate(url);
            }
        }
        catch (Exception ex)
        {
            Log.Write("left return: " + ex.Message);
            try { f.Chat.Core!.Navigate(url); } catch { }
        }
        var ready = false;
        var fellBack = false;
        var lastWrongCheck = 0L;
        while (Environment.TickCount64 - t0 < 30000)
        {
            if (token != _leftToken) return;
            var here = f.Chat.Url;
            // 判定は軽い探査だけにする。前は f.Composer.ActAsync("state")
            // （文書全体の走査）を100msごとに2回回していて、復帰直後の
            // 描画そのものを遅らせていた。探査は入力欄の有無と、
            // 2フレーム描けたか（rAF の二重）だけを見る
            var probe = await ProbeAsync();
            if (ChatUrl.MatchesChat(here, mark) && probe is { Composer: true, Painted: true })
            { ready = true; break; }
            // 戻り先が別のページだった回と、失敗が返った回は遷移し直す。
            // 描けかけを時間で見切ると振り出しに戻るので、見切りは
            // 失敗と行き先違いのときだけだ（2026-12-22 実機で14.5秒）。
            // 行き先違いの判定は500msに1回まで
            var wrong = false;
            if (route == "back" && !fellBack
                && Environment.TickCount64 - lastWrongCheck > 500)
            {
                lastWrongCheck = Environment.TickCount64;
                wrong = !ChatUrl.MatchesChat(here, mark)
                    && !ChatUrl.MatchesChat(here, f.S.CallChatId.Trim())
                    && ChatUrl.IsMuseUrl(here)
                    && probe is { Composer: true };
            }
            if ((_leftNavFailed || wrong) && !fellBack)
            {
                fellBack = true;
                route += wrong ? "-wrong-then-navigate" : "-then-navigate";
                _leftNavFailed = false;
                Log.Write($"left return: falling back to navigate ({route})");
                try { f.Chat.Core!.Navigate(url); } catch { }
            }
            await Task.Delay(100);
        }
        if (token != _leftToken) return;
        _leftNavOurs = false;
        Park = LeftPark.None;
        var readyMs = Environment.TickCount64 - t0;
        Log.Write($"left return ({source}): to={PageLabel(url)} route={route} "
                + $"ready={ready} ms={readyMs}");
        if (ready && draft.Length > 0) await RestoreDraftAsync(draft);
        // 静止画はここでは消さない。DOM の合図より Chromium の合成が
        // 数百ms遅れるので、実物の絵が出た合図は見張り（RestoreFrame）
        // が持つ。覆いだけ先に外す
        await RemoveLeftCoverAsync();
        if (ready) f.Window.ScheduleFrameCapture("returned", 1200);
        if (_restoreT0 > 0)
        {
            Log.Write($"restore timing ({_restoreSource}): show->ready ms={readyMs} "
                    + $"show->coverOff ms={Environment.TickCount64 - _restoreT0}");
            _restoreT0 = 0;
        }
        f.Refresh();
    }

    /// <summary>
    /// 戻りの判定専用の軽い探査。入力欄が在るかと、rAF が2フレーム
    /// 回ったかだけを返す。文書全体の走査はしない。新しい文書では
    /// rAF の印は自然に消えるので、遷移を挟んでも前の文書の
    /// 「描けた」を拾わない。
    /// </summary>
    public async Task<(bool Composer, bool Painted)?> ProbeAsync()
    {
        try
        {
            var raw = await f.Chat.Core!.ExecuteScriptAsync("""
                (() => {
                  if (window.__wakePainted === undefined) {
                    window.__wakePainted = 0;
                    requestAnimationFrame(() =>
                      requestAnimationFrame(() => { window.__wakePainted = 1; }));
                  }
                  const c = document.querySelector(
                    'textarea,[contenteditable="true"],[role="textbox"]');
                  return JSON.stringify({ composer: !!c,
                    painted: window.__wakePainted === 1 });
                })()
                """);
            var json = JsonSerializer.Deserialize<string>(raw) ?? "";
            using var doc = JsonDocument.Parse(json);
            return (doc.RootElement.GetProperty("composer").GetBoolean(),
                    doc.RootElement.GetProperty("painted").GetBoolean());
        }
        catch { return null; }
    }

    /// <summary>戻った先の入力欄が空だった回だけ、控えていた書きかけを
    /// 編集コマンドで書き戻す。履歴で戻れて書きかけが残っていた回は
    /// 何もしない（二重にしない）。</summary>
    async Task RestoreDraftAsync(string draft)
    {
        var s = await f.Composer.ActAsync("state");
        if (!s.HasComposer || s.Text.Length > 0) return;
        try
        {
            await f.Chat.Core!.ExecuteScriptAsync(
                "(() => { const T = " + JsonSerializer.Serialize(draft) + ";"
                + " const els=[...document.querySelectorAll('textarea,[contenteditable=\"true\"],[role=\"textbox\"]')]"
                + ".filter(e=>e.getBoundingClientRect().width>140);"
                + " const c=els.sort((a,b)=>b.getBoundingClientRect().bottom-a.getBoundingClientRect().bottom)[0];"
                + " if(!c) return 'none'; c.focus();"
                + " document.execCommand('insertText', false, T); return 'ok'; })()");
            Log.Write($"left draft restored: chars={draft.Length}");
        }
        catch (Exception ex) { Log.Write("left draft restore: " + ex.Message); }
    }

    async Task RestoreDraftWhenDrawnAsync(int token)
    {
        var draft = _leftDraft;
        if (draft.Length == 0) return;
        for (var i = 0; i < 40 && token == _leftToken; i++)
        {
            if ((await f.Composer.ActAsync("state")).HasComposer)
            { await RestoreDraftAsync(draft); return; }
            await Task.Delay(400);
        }
    }

    /// <summary>
    /// 窓が出た合図のうち、こちらが出したものではない分（見分けるのは窓）。
    /// タスクバーから最小化を戻す回は Summon を通らないので、ここで拾って
    /// チャットを見るつもりの呼び出しとして扱う。
    /// </summary>
    public void OnShownExternally(string source)
    {
        if (f.CallBusy || f.Window.Hidden) return;
        _restoreT0 = Environment.TickCount64; _restoreSource = source;
        _ = f.Meter.RunAsync("restore " + source, 10);
        if (Park is LeftPark.Parked or LeftPark.Parking)
        {
            var target = _leftReturnUrl;
            if (target.Length > 0) f.Window.ShowFrame(target, source);
            _ = ReturnLeftAsync(source);
        }
        else if (Park == LeftPark.Failed)
        {
            Park = LeftPark.None;
            _leftReturnUrl = "";
        }
        else if (f.Chat.Ready)
        {
            // 待機が走らなかった短い最小化。ページは同じ文書のままだが、
            // Chromium の描き直しは起きるので今のページの絵を出す
            f.Window.ShowFrame(f.Chat.Url, source);
        }
    }

    /// <summary>
    /// 本人が見えている左を自分で動かしたら、覚えていた戻る先は捨てる。
    /// 通話が終わって通話用のまま残ったあとに別のチャットを開いた回で、
    /// 次のマウスの呼び出しが古いページへ戻す形にしないためだ。
    /// </summary>
    void NoteLeftSourceChanged()
    {
        if (f.Window.Hidden || _leftNavOurs) return;
        if (Park == LeftPark.Parked
            && !ChatUrl.MatchesChat(f.Chat.Core!.Source, f.S.CallChatId.Trim()))
        {
            Park = LeftPark.None;
            _leftReturnUrl = ""; _leftDraft = "";
            _ = RemoveLeftCoverAsync();
        }
    }

    /// <summary>
    /// 通話の呼び出しで窓を出す。左は通話用のまま見せる。移し損ねて
    /// いた回だけ覆いの下で左を移し始める（待たない。通話は右が受ける）。
    /// </summary>
    public void ShowForCall()
    {
        PrepareForCall();
        var wasVisible = !f.Window.Hidden;
        f.Window.ShowInFront();
        // 声の回は通話用の絵を出す。出ている時間は通話が立つまでだけ
        // （割り振りが始まった瞬間に消す。MainWindow.Layout.cs の門）
        if (!wasVisible && Park == LeftPark.Parked && f.S.CallChatId.Trim().Length > 0)
            f.Window.ShowFrame(
                ChatUrl.BuildThreadUrl(f.Defs.ThreadTemplate, f.S.CallChatId.Trim()), "voice");
    }

    /// <summary>隠れている間に通話用へ移った左の絵。覆いが掛かっていると
    /// 覆いのベタが写るので、隠れている間だけ覆いを外して取り直し、
    /// 掛け直す。見えている回には呼ばない。</summary>
    async Task CaptureParkedFrameAsync(int token)
    {
        if (!f.Window.Hidden) return;
        await RemoveLeftCoverAsync();
        await Task.Delay(400);
        if (token != _leftToken || !f.Window.Hidden) { if (f.Window.Hidden) await CoverLeftAsync(); return; }
        await f.Window.CaptureFrameAsync("parked", allowHidden: true);
        if (f.Window.Hidden) await CoverLeftAsync();
    }

    /// <summary>左のページができたところで、行き先の変化と覆いの面倒を見始める。</summary>
    public void Attach(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        f.Chat.NavigationFailed += () => { if (_leftNavOurs) _leftNavFailed = true; };
        // 左がチャットを変えたら、右の追従を予約する。予約は毎回
        // やり直しになるので、短い間に何回も切り替えられた回は
        // 最後の1つだけに移るし、左の読み込みとも重ならない
        core.SourceChanged += (_, _) =>
        {
            NoteLeftSourceChanged();
            if (f.Window.InFront) f.Standby.Schedule(Standby.FollowDelayMs, "follow");
        };
        // 左の覆いも遷移先の文書へ掛け直す。503の白いページや、
        // 待機中の通話用チャットが一瞬見えないためだ
        core.DOMContentLoaded += (_, _) =>
        {
            if (Covered) _ = core.ExecuteScriptAsync(PageCover.Js(f.S));
        };
    }

}
