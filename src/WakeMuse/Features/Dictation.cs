using System.Text.Json;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 音声入力（2026-12-22 作者決定）。
/// Muse は喋らない。始めると録音、止めると文字起こしが今見ている
/// チャットの入力欄へ入って送信待ち、さらにもう一度で送信。途中で
/// 捨てることもできる。ボタンの形と押し方（長押し等）は見た目側の
/// MainWindow.Dictation.cs にあり、ここは状態と手順だけを持つ。
///
/// 経路は muse.ai 自身のマイクを JS で押す分で（Composer）、
/// 資格情報も中継も要らない。公開版の利用者が自分のログインのまま
/// 使える。入力欄へはこちらで文字を流し込まないので、書きかけの文字は
/// 公式側の作りのまま残り、文字起こしはそこへ足される。送信待ちの
/// 取り消しだけは、録音前の文字列へ戻す（書きかけを消さない）。
///
/// 相手は常に左の、今見ているチャットだ。右のチャットが出るのは通話の
/// 間だけで、その間は使えないので、行き先が割れる場面が無い。
/// マイクは通話と同じ選び方で掴む。任せると Chromium は Windows 既定の
/// 仮想マイクを掴み、無音のまま文字起こしが空になる（実機で確認済みの
/// 落とし穴）。音声入力の間は合言葉を受けない。録音中はもちろん、
/// 送信待ちでも文章への言及で「ミューズ」と言うのは普通のことなので、
/// 流れが終わる（送信か取り消しで待機へ戻る）まで止めておく。
/// </summary>
internal sealed class Dictation(FeatureContext f)
{
    const string StuckStatus = "録音を止められませんでした";
    static readonly TimeSpan FailedFor = TimeSpan.FromSeconds(2);

    string _textBefore = "";
    bool _confirmed, _stopPending;
    int _generation;
    IUiTimer? _failedTimer;

    public DictationState State { get; private set; } = DictationState.Idle;
    public long RecordingSinceMs { get; private set; }

    public bool HoldsMicrophone => DictationRules.HoldsMicrophone(State);

    /// <summary>音声入力の流れが終わるまで合言葉を受けない区間か
    /// （送信待ちを含む。規則は DictationRules.SuppressesWakeWord）。</summary>
    public bool SuppressesWakeWord => DictationRules.SuppressesWakeWord(State);

    /// <summary>今の状態で押したときの動き。始める・止める・送る。</summary>
    public void Tap()
    {
        switch (DictationRules.Tap(State, f.S.Muted, f.CallBusy))
        {
            case DictationTap.Start: _ = StartAsync(); break;
            case DictationTap.Stop: _ = StopAsync(); break;
            case DictationTap.Send: _ = SendAsync(); break;
        }
    }

    /// <summary>開始中のもう1回押し。録音が立ったらすぐ止める約束として覚える。</summary>
    public void StopWhenReady() => _stopPending = true;

    void Set(DictationState state)
    {
        State = state;
        // 止められなかった旨は録音中の間だけ出す。終わりが見えた回に
        // 状態の1行へ残り続けないように、ここで一緒に落とす
        if (state != DictationState.Recording && f.VoiceStatus == StuckStatus)
            f.VoiceStatus = "";
        // 共通の受け口は変化した瞬間だけ書く。固まった回に、どの状態の
        // まま何msいたかがログで読める
        StateLog.Note("dictation", state.ToString().ToLowerInvariant());
        f.Raise(AppPart.Dictation);
        // 録音の開始で合言葉を止め、終わったら戻す（WakeControl が判定する）
        f.NoteWakeState();
    }

    /// <summary>失敗の顔は2秒だけ出して待機へ戻す。</summary>
    void Fail(int gen)
    {
        if (gen != _generation) return;
        Set(DictationState.Failed);
        _failedTimer ??= f.Ui.CreateTimer(FailedFor, () =>
        {
            _failedTimer?.Stop();
            if (State == DictationState.Failed) Set(DictationState.Idle);
        });
        _failedTimer.Stop();
        _failedTimer.Start();
    }

    /// <summary>
    /// 公式のマイクが取りに来た1回だけ、合言葉側と同じ実マイクを渡す。
    /// 武装していない呼び出しは素通しなので、通話の差し替えと喧嘩しない。
    /// </summary>
    async Task ArmMicAsync()
    {
        var mic = await f.Mic.ResolveAsync();
        var target = JsonSerializer.Serialize(new
        {
            name = mic?.FriendlyName ?? "",
            id = mic?.Id ?? "",
            origin = mic?.Origin ?? "none",
        });
        Log.Write("dictation mic target " + (mic is null ? "none"
            : $"origin={mic.Origin} name={mic.FriendlyName}"));
        var script = "(() => { window.__wakeDictationMic = " + target + ";"
            + " window.__wakeDictation = { armed: true, events: [] };"
            + " if (window.__wakeDictationInstalled) return 'rearmed';"
            + " window.__wakeDictationInstalled = true;"
            + " const MIC = { get name() { return window.__wakeDictationMic?.name || ''; },"
            + " get id() { return window.__wakeDictationMic?.id || ''; },"
            + " get origin() { return window.__wakeDictationMic?.origin || 'none'; } };\n"
            + MicTarget.AcquireJs + """
                const prev = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
                navigator.mediaDevices.getUserMedia = async (constraints) => {
                  const d = window.__wakeDictation;
                  if (!d || !d.armed || !(constraints && constraints.audio))
                    return await prev(constraints);
                  d.armed = false;   // 1回だけ
                  return await acquireMic(prev, constraints,
                    (n, detail) => d.events.push(n + '(' + (detail || '') + ')'));
                };
                return 'armed';
              })()
            """;
        try { await f.Chat.Core!.ExecuteScriptAsync(script); }
        catch (Exception ex) { Log.Write("dictation mic arm: " + ex.Message); }
    }

    async Task DisarmMicAsync(bool logEvents = false)
    {
        try
        {
            var raw = await f.Chat.Core!.ExecuteScriptAsync(
                "(() => { const d = window.__wakeDictation;"
                + " if (d) d.armed = false;"
                + " return d ? d.events.join(' ') : ''; })()");
            if (logEvents && JsonSerializer.Deserialize<string>(raw) is { Length: > 0 } ev)
                Log.Write("dictation mic " + ev);
        }
        catch { /* ページが入れ替わっていれば差し替えごと消えている */ }
    }

    /// <summary>どのボタンを押したかの記録。候補の一覧は長すぎるので
    /// 選んだ分と、その周りだけを残す。</summary>
    static string PickDiag(string diag)
    {
        var i = diag.IndexOf(" rec=", StringComparison.Ordinal);
        var t = i >= 0 ? diag[i..] : diag;
        var b = t.IndexOf(" btns=", StringComparison.Ordinal);
        if (b >= 0) t = t[..b] + " |" + t[(b + 6)..Math.Min(t.Length, b + 700)];
        return t.Length > 1100 ? t[..1100] : t;
    }

    async Task StartAsync()
    {
        var gen = ++_generation;
        _stopPending = false;
        var pressedAt = Environment.TickCount64;
        Set(DictationState.Starting);
        if (!await f.Chat.WaitReadyAsync()) { Fail(gen); return; }
        await ArmMicAsync();
        if (gen != _generation) return;
        // 読み込みの最中は入力欄がまだ無いことがある。少しだけ粘る
        var deadline = Environment.TickCount64 + 6000;
        while (true)
        {
            if (gen != _generation) return;
            var r = await f.Composer.ActAsync("start");
            if (r.Ok)
            {
                _textBefore = r.Text;
                RecordingSinceMs = Environment.TickCount64;
                _confirmed = r.Pill;   // ピルを実際に見た回だけ
                Log.Write($"dictation start {r.Reason} beforeChars={r.Text.Length} ms={Environment.TickCount64 - pressedAt}");
                Set(DictationState.Recording);
                if (_stopPending)
                { _stopPending = false; _ = StopAsync(); return; }
                _ = WatchRecordingAsync(gen, pressedAt);
                return;
            }
            if (Environment.TickCount64 >= deadline)
            {
                Log.Write($"dictation start failed: {r.Reason} {r.Summary}{PickDiag(r.Diag)}");
                await DisarmMicAsync();
                Fail(gen);
                return;
            }
            await Task.Delay(80);
        }
    }

    /// <summary>
    /// 録音の見張り。終わったと読むのは、見えていたピルが消えた回と、
    /// 入力欄が戻ってきている回だけだ（規則は DictationRules.DecideWatch）。
    /// 前の作りはピルを一度も見ていなくても4秒で「確認済み」にして
    /// いたので、ピルの形を拾えない回はそのまま「向こうで終わった」に
    /// 化けて、こちらだけが待機へ戻り録音が残った。
    /// </summary>
    async Task WatchRecordingAsync(int gen, long pressedAt = 0)
    {
        var gone = 0;
        var startedAt = pressedAt > 0 ? pressedAt : RecordingSinceMs;
        while (gen == _generation && State == DictationState.Recording)
        {
            // 公式のピルが立つまでは細かく、立ったら粗く。以前は最初の
            // 確認が1秒後で、短く録って止めた回が「未確認」扱いになり、
            // 空の判定が9秒まで伸びていた（2026-12-22 実機で9.5秒）
            await Task.Delay(_confirmed ? 500 : 50);
            if (gen != _generation || State != DictationState.Recording) return;
            var r = await f.Composer.ActAsync("state");
            if (r.Pill)
            {
                if (!_confirmed)
                {
                    Log.Write($"dictation pill ms={(pressedAt > 0 ? Environment.TickCount64 - pressedAt : -1)}");
                    await DisarmMicAsync(logEvents: true);
                }
                _confirmed = true; gone = 0; continue;
            }
            gone++;
            switch (DictationRules.DecideWatch(_confirmed, r.Pill, r.HasComposer,
                        Environment.TickCount64 - startedAt, gone))
            {
                case DictationRules.Watch.Ended:
                    Log.Write("dictation recording ended on the web side");
                    await WaitForTextAsync(gen);
                    return;
                case DictationRules.Watch.NeverAppeared:
                    // 入力欄のままピルが立たなかった。録音は立っていないか、
                    // もう終わっている。要約を1回だけ取って残し、文字の
                    // 待ちへ進む（入っていれば送信待ち、空なら待機）
                    var sum = await f.Composer.ActAsync("summary");
                    Log.Write("dictation pill never appeared " + sum.Summary);
                    await WaitForTextAsync(gen);
                    return;
            }
        }
    }

    /// <summary>
    /// 停止や取り消しが空振りして、終わった証拠も無い回。失敗の顔を
    /// 出して待機へは戻さない。録音中の状態へ正直に戻し、見張りを
    /// 張り直す。もう一度押す、長押しで捨てる、Web側で止める、の
    /// どれでも次の一手が生きていて、録りっぱなしを放置しない。
    /// 画面の要約はここで1行残す（ポーリングでは取らない）。
    /// </summary>
    void KeepRecording(int gen, string why, string summary)
    {
        Log.Write($"dictation {why}: recording may remain, back to recording {summary}");
        StateLog.Miss("dictation", why, StateLog.Snapshot());
        if (gen != _generation) return;
        Set(DictationState.Recording);
        f.SetVoiceStatus(StuckStatus);
        _ = WatchRecordingAsync(gen);
    }

    async Task StopAsync()
    {
        var gen = _generation;
        Set(DictationState.Transcribing);
        var pressedAt = Environment.TickCount64;
        // 押し下げで開始するようになったぶん、公式のピルが立つ前に
        // 停止へ来る回がある。ピルが出るまで短く粘ってから諦める
        var r = await f.Composer.ActAsync("stop");
        while (!r.Ok && gen == _generation
               && Environment.TickCount64 - pressedAt < 2500)
        {
            await Task.Delay(50);
            if (gen != _generation) return;
            r = await f.Composer.ActAsync("stop");
            if (r.HasComposer && !r.Pill
                && Environment.TickCount64 - pressedAt > 1200) break;
        }
        Log.Write($"dictation stop-press ms={Environment.TickCount64 - pressedAt}");
        Log.Write($"dictation stop ok={r.Ok} {r.Reason} {r.Summary}{PickDiag(r.Diag)}");
        await DisarmMicAsync(logEvents: true);
        if (!r.Ok)
        {
            // 入力欄が戻っている回だけ、向こうで終わった証拠がある。
            // ピルが残っている回と、どちらも見えない回は録音中へ戻す。
            // 失敗の顔を出して待機へ戻すと、録りっぱなしがそのまま残る
            if (DictationRules.AfterMiss(r.Pill, r.HasComposer)
                    == DictationRules.Recovery.KeepRecording)
            { KeepRecording(gen, "stop missed", r.Summary); return; }
        }
        await WaitForTextAsync(gen);
    }

    /// <summary>
    /// 文字起こしが入力欄へ入るのを待つ。判定は「録音前の文字列から
    /// 変わったか」。書きかけだけでは送信待ちに寄せないし、無音で
    /// 止めたときはそのまま待機へ戻る。途中で書き換わることがあるので、
    /// 処理中の印が消えたらすぐ送信待ちにする。
    /// </summary>
    async Task WaitForTextAsync(int gen)
    {
        if (State != DictationState.Transcribing)
            Set(DictationState.Transcribing);
        var started = Environment.TickCount64;
        var restops = 0;
        string? last = null;
        long lastChange = started, settledSince = 0, textAt = 0;
        while (gen == _generation)
        {
            var r = await f.Composer.ActAsync("state");
            var now = Environment.TickCount64;
            var elapsed = now - started;
            if (DictationRules.HasDictatedText(_textBefore, r.Text))
            {
                if (textAt == 0) textAt = now;
                if (r.Text != last) { last = r.Text; lastChange = now; }
                // 公式の処理中の印が消えていれば文字は確定している。
                // 以前は300ms間隔で2回同じになるまで待ち、文字が入って
                // から約600msをこちらで足していた（2026-12-22 実測。
                // 文字自体は停止から約300msで入っていた）
                if (!r.Busy || now - lastChange > 300 || elapsed > 20000)
                {
                    Log.Write($"dictation ready chars={r.Text.Length} ms={elapsed} textMs={textAt - started}");
                    Set(DictationState.SendReady);
                    _ = WatchSendReadyAsync(gen);
                    return;
                }
            }
            else
            {
                // 停止を押したのにピルが残っている回。合成クリックが
                // 吸われた形で、放っておくと録りっぱなしになる。2回まで
                if (r.Pill && elapsed > 1500 && restops < 2)
                {
                    restops++;
                    var again = await f.Composer.ActAsync("stop");
                    Log.Write($"dictation stop retry={restops} ok={again.Ok} {again.Reason} {again.Summary}");
                    settledSince = 0;
                    await Task.Delay(200);
                    continue;
                }
                // 押し直してもピルが残る回。45秒の上限まで輪を回して
                // 待機へ落ちるのが前の形で、その間もその後も録りっぱなし
                // だった。録音中へ戻して、本人の次の一手に渡す
                if (r.Pill && restops >= 2 && elapsed > 6000)
                {
                    var sum = await f.Composer.ActAsync("summary");
                    KeepRecording(gen, "pill remained after stop", sum.Summary);
                    return;
                }
                // 入力欄が戻り、ピルも処理中の印も無い姿が続けば、空で
                // 終わったと読める。以前は無条件に4秒、未確認なら9秒
                // 輪を回し続けていた。無音で止めた回が一番重く感じたのは
                // この固定待ちだ
                if (r.HasComposer && !r.Pill && !r.Busy)
                {
                    if (settledSince == 0) settledSince = now;
                    if (now - settledSince > 450)
                    {
                        Log.Write($"dictation empty ms={elapsed}");
                        Set(DictationState.Idle);
                        return;
                    }
                }
                else settledSince = 0;
                if (elapsed > 45000)
                {
                    // 入力欄が見えている回は空で終わったと読める。
                    // どちらも見えないまま上限へ来た回は、終わった証拠が
                    // 無いので待機へは落とさない
                    if (DictationRules.AfterMiss(r.Pill, r.HasComposer)
                            == DictationRules.Recovery.KeepRecording)
                    {
                        var sum = await f.Composer.ActAsync("summary");
                        KeepRecording(gen, "wait timed out", sum.Summary);
                        return;
                    }
                    Log.Write($"dictation empty ms={elapsed} (timeout)");
                    Set(DictationState.Idle);
                    return;
                }
            }
            await Task.Delay(60);
        }
    }

    /// <summary>Web 側で自分で送った／消した場合は、こちらも待機へ戻す。</summary>
    async Task WatchSendReadyAsync(int gen)
    {
        while (gen == _generation && State == DictationState.SendReady)
        {
            await Task.Delay(800);
            if (gen != _generation || State != DictationState.SendReady) return;
            var r = await f.Composer.ActAsync("state");
            if (r.Ok && r.Text.Length == 0) { Set(DictationState.Idle); return; }
        }
    }

    async Task SendAsync()
    {
        var gen = _generation;
        Set(DictationState.Sending);
        // 入力欄の中身が手で直されていても、そのまま送る。直してから
        // 押すのが自然な使い方で、こちらが入れた分と比べる理由が無い
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var r = await f.Composer.ActAsync("send");
            Log.Write($"dictation send attempt={attempt} ok={r.Ok} {r.Reason} {r.Summary}");
            if (r.Reason == "empty") { Set(DictationState.Idle); return; }
            if (!r.Ok) { Fail(gen); return; }
            // 送れたかどうかは入力欄が空になったことで確かめる。合成入力の
            // 最初の1回が吸われることがあるので、変わっていなければ1回だけ
            // 押し直す。空を見てから止めるので二重送信にはならない
            var deadline = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < deadline)
            {
                await Task.Delay(50);
                if ((await f.Composer.ActAsync("state")).Text.Length == 0)
                { Set(DictationState.Idle); return; }
            }
        }
        Log.Write("dictation send: composer did not empty " + (await f.Composer.ActAsync("summary")).Summary);
        Fail(gen);
    }

    /// <summary>
    /// 長押しの取り消し。録音中は文字起こしせずに捨て、送信待ちは
    /// 録音前の文字列へ戻す。通話の開始やミュートからも呼ばれる。
    /// </summary>
    public async Task CancelAsync(DictationState? from = null)
    {
        var state = from ?? State;
        if (state is DictationState.Idle or DictationState.Failed) return;
        var gen = ++_generation;
        Set(DictationState.Idle);
        if (!f.Chat.Ready) return;
        if (state is DictationState.Recording or DictationState.Starting)
        {
            var r = await f.Composer.ActAsync("cancel");
            Log.Write($"dictation cancel recording ok={r.Ok} {r.Reason} {r.Summary}{PickDiag(r.Diag)}");
            // 絵はもう待機へ戻してある。ここは裏の確認だけで、固定で
            // 待たずピルが消えたらすぐ終える
            var s = await f.Composer.ActAsync("state");
            // 開始直後の取り消しでは、ピルが後から立つ回がある。少しだけ
            // 見張って、立ったらもう一度捨てる。録りっぱなしを残さない
            for (var i = 0; i < 16 && (s.Pill || (state == DictationState.Starting && i < 10)); i++)
            {
                await Task.Delay(50);
                s = await f.Composer.ActAsync("state");
                if (s.Pill && state == DictationState.Starting)
                { await f.Composer.ActAsync("cancel"); state = DictationState.Recording; }
            }
            Log.Write($"dictation cancel-checked pill={s.Pill}");
            if (s.Pill)
            {
                // キャンセルが無かった作り。停止して、入ってきた分を戻す
                // ところまでやる。録りっぱなしを残す方がずっと悪い
                Log.Write("dictation cancel: recording remained, stopping");
                var stopped = await f.Composer.ActAsync("stop");
                Log.Write($"dictation cancel stop ok={stopped.Ok} {stopped.Reason} {stopped.Summary}");
                for (var i = 0; i < 8; i++)
                {
                    await Task.Delay(400);
                    s = await f.Composer.ActAsync("state");
                    if (s.Text != _textBefore && s.HasComposer)
                        await f.Composer.SetTextAsync(_textBefore, s.Text);
                    if (!s.Pill && i >= 2) break;
                }
            }
            // ピルが消えてから入力欄が戻るまでには少し間がある。ここを
            // 待たずに判定すると、捨てられた回まで録音中へ戻してしまう
            for (var i = 0; i < 16 && !s.Pill && !s.HasComposer; i++)
            {
                await Task.Delay(50);
                s = await f.Composer.ActAsync("state");
            }
            await DisarmMicAsync();
            // ピルが残っている回と、入力欄も戻らない回（ピルの形自体を
            // 拾えていない回を含む）は、捨てられた証拠が無い。待機の
            // 絵のままにせず録音中へ戻し、見張りと次の一手に渡す
            if (DictationRules.AfterMiss(s.Pill, s.HasComposer)
                    == DictationRules.Recovery.KeepRecording)
            {
                var sum = await f.Composer.ActAsync("summary");
                KeepRecording(gen, "cancel missed", sum.Summary);
                return;
            }
        }
        else if (state == DictationState.SendReady)
        {
            var current = (await f.Composer.ActAsync("state")).Text;
            var r = await f.Composer.SetTextAsync(_textBefore, current);
            Log.Write($"dictation discard ok={r.Ok} {r.Reason} restoredChars={_textBefore.Length}");
        }
        if (gen == _generation) Set(DictationState.Idle);
    }
}
