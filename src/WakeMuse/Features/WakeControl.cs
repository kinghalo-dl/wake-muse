using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 合言葉を聞くかどうかの判定と、拾ったときの行き先。通話中は聞き取りを
/// 止める（Museの声で再発火しないため）。ミュート中はマイク取得自体を止める。
/// 止める条件が変わりうる所は FeatureContext.NoteWakeState を呼ぶ。
/// 判定はここの Sync の1か所だけにある。
/// </summary>
internal sealed class WakeControl
{
    readonly FeatureContext f;
    public WakeWordListener Listener { get; }

    public WakeControl(FeatureContext context)
    {
        f = context;
        Listener = new WakeWordListener(m => Log.Write("wake " + m))
        {
            Endpointing = VoiceRuntime.Endpointing,
            Sensitivity = VoiceRuntime.Sensitivity,
        };
        Listener.Detected += (_, _) =>
        {
            // 状態の採取だけは検出の瞬間に。前面ウィンドウは今のものが
            // 「これ」の指す先になる。反応音はここでは鳴らさない
            VoiceRuntime.CaptureForVoice("wake");
            f.Ui.Post(f.Voice.Flash);
            if (f.S.VoiceCommandEnabled && !Listener.SuppressCommands)
                f.Ui.Post(f.Command.OnWakeHeard);
        };
        Listener.ContinuationWaiting += () =>
        {
            // 静かなまま500ms過ぎた回だけの短音。続きを言い出している回には出さない
            if (f.S.VoiceChimeEnabled) WakeChime.PlayPicked(f.S.VoiceChimeVolumePercent);
        };
        Listener.CommandRecording += () => f.Ui.Post(f.Command.OnRecording);
        Listener.CommandRecorded += u =>
            f.Ui.Post(() => _ = f.Command.OnRecordedAsync(u, Listener));
        Listener.WakeOnly += (_, _, _) =>
        {
            if (f.S.VoiceChimeEnabled) WakeChime.Play(f.S.VoiceChimeVolumePercent);
            f.Ui.Post(OnDetected);
        };
        // 積むだけで受ける。SetStatusLocked はリスナーの _lock の中で
        // 発火するので、同期の Invoke だと「準備中の裏スレッドが _lock を
        // 持ってUIを待ち、UIが _lock を取りに行って裏を待つ」形で互いに
        // 待ち合う（モデルの読み込み中は _lock を長く持つため、窓は広い）。
        // 描き直しはリスナーの状態を読まないので、後から走っても古い
        // 値を掴むことはない
        Listener.StatusChanged += () => f.Ui.Post(f.Refresh);
        // 声が来たときだけ描画のタイマーを起こす。静かな常駐中は止まったまま
        Listener.VoiceHeard += () => f.Ui.Post(() => f.Raise(AppPart.Voice));
    }

    /// <summary>条件の変わり目を見始める。窓ができてから呼ぶ。</summary>
    public void Attach()
    {
        f.WakeStateMayHaveChanged += Sync;
        f.Store.Changed += Sync;
    }

    void OnDetected()
    {
        f.Command.Clear();
        if (f.S.Muted || f.CallBusy) return;
        // 検出が音声入力の開始と競合した回の保険。検出の合図はワーカー
        // から積まれて届くので、その間に音声入力が始まっている
        // ことがある。音声入力の間は合言葉を受けないのが決めなので、
        // ここでも同じ条件で落とす
        if (f.Dictation.SuppressesWakeWord) return;
        // まず聞き取りを止める。通話の開始を待ってから止めると、その間に
        // 言い直しや Muse の声でもう1回発火する余地が残る
        Listener.Stop(unloadModel: false, "detected");
        if (f.Window.FirstRunVisible)
        {
            // 初回は成功体験だけ。いきなり通話は始めない。
            f.Window.FinishFirstRun();
            f.Window.ShowInFront();
            return;
        }
        // 前面で見ていた回はそのチャット、そうでなければ通話用
        _ = f.Call.StartAsync("wake-word", f.Window.InFront);
    }

    public void Sync()
    {
        f.Raise(AppPart.Listening);
        // モデルを降ろすのは合言葉オフと終了だけ。ミュートの約束は取得
        // 自体を止めることで、Stop はどちらでも WasapiCapture を止めて
        // 破棄する。ミュートのたびにモデルまで降ろすと、解除のたびに
        // 94MBの読み込み直しが入って聞き取りが戻るまで待たされる。
        // 両方立っている回はオフの方が勝つ（使わないものを残さない）。
        // 聞き取りの状態は変化した回だけログに残す（StateLog）。ここは
        // 何回呼ばれても同じ状態なら書かれないので、呼ぶ側で間引かない
        if (!f.S.WakeEnabled)
        { StateLog.Note("wake", "disabled"); Listener.Stop(unloadModel: true, "disabled"); return; }
        if (f.S.Muted)
        { StateLog.Note("wake", "muted"); Listener.Stop(unloadModel: false, "muted"); return; }
        if (f.CallBusy)
        { StateLog.Note("wake", "in-call"); Listener.Stop(unloadModel: false, "in call"); return; }
        // 音声入力の間は検出だけ止める。録音中に「ミューズ」と言ったら
        // 通話が始まる形を避けるのが目的で、範囲は録音中だけでなく
        // 送信待ちまで含める（DictationRules.SuppressesWakeWord）。
        // 送信待ちでも文章への言及で合言葉を口にするのは普通のことで、
        // マイクが空いているからといって通話の呼びかけとは限らない。
        // マイクを閉じて開き直す理由は無い。その開け閉めと認識器の
        // 作り直し・列挙が、開始と終了の瞬間にPC全体を引っかけていた
        // （2026-12-22 実機）。まだ聞き取りが立っていない回は、音声入力
        // の間にわざわざ起こさず終わってから起こす
        if (f.Dictation.SuppressesWakeWord)
        {
            StateLog.Note("wake", "suspended-dictation");
            Listener.SetSuspended(true);
            return;
        }
        Listener.SetSuspended(false);
        // 声の命令を録っている最中に止めると、自分の録音を止めることになる
        if (Listener.RecordingCommand) { StateLog.Note("wake", "recording-command"); return; }
        StateLog.Note("wake", "listening");
        Listener.Start(new WakeWordListener.WakeOptions(
            new[] { "ミューズ", "ミュー ズ" },
            new[] { "ニュース", "ヒューズ", "アミューズ", "ミューズリー", "ミュージック",
                    "ミュージカル", "ミュージアム", "ミュート", "ミュータント", "ミューチュアル" },
            Math.Clamp(f.S.WakeConfidence, 0.2, 0.9),
            UsePartial: true, PartialStableMs: 150, CooldownMs: 5000, ResumeGraceMs: 1200,
            InputGain: 1.0, ModelPath: "", AutoDownloadModel: true,
            CaptureDeviceId: f.S.MicDeviceId,
            CommandEnabled: f.S.VoiceCommandEnabled,
            ContinuationWaitMs: f.S.VoiceCommandContinuationWaitMs,
            // 設定で名指ししたマイクは仮想でも尊重する。自動の回だけ実マイクを先に掴む
            PreferredMicIsExplicit: !string.IsNullOrWhiteSpace(f.S.MicDeviceId)));
    }
}
