using WakeMuse.Core;
using WakeMuse.Services;
using WakeMuse.VoiceVerbs;

namespace WakeMuse.Features;

/// <summary>
/// 合言葉のあとに続きがあった回の行き先。既定は通話で、録った発話を
/// そのまま公式通話へ聞かせる。文字送信は、通話が立たなかった回の
/// 落とし先として残してある（言ったことを捨てないため）。
///
/// 録音と分岐は <see cref="WakeWordListener"/> が持つ（音の時刻で判定する
/// ためで、UI のスレッドでは遅れが無音の長さに化ける）。反応音を検出の
/// 瞬間に鳴らさないのが大事なところだ。続きの頭に被って録音にも入るし、
/// スピーカーから回り込んだ音を声と読む恐れもある。だから音は、静かな
/// まま500ms過ぎたときの短音、続きが無いと決まって通話へ行くとき、
/// 言い終わって録音が畳めたときにだけ出す。
///
/// 通話先は、窓を前面で見ていた回はそのチャット、そうでなければ
/// 通話用サブチャット（CallRouting）。
/// 設定の「合言葉の後に続く言葉をそのまま聞く」を切れば文字送信に戻る。
/// </summary>
internal sealed class WakeCommand(FeatureContext f)
{
    public bool Busy { get; private set; }
    // 合言葉を聞いた瞬間に窓を前面で見ていたか。録音の間にこちらが
    // 窓を出すので、通話を始める時点ではもう分からない
    bool _wakeInFront;

    public void OnWakeHeard()
    {
        // 続きを待つ間（既定1.5秒）、画面が何も変わらないと拾えたのか分からない
        Busy = true;
        _wakeInFront = f.Window.InFront;
        f.Voice.SetCommandPhase(VoiceVisualState.Listening);
        f.Voice.Flash();   // 合言葉を拾った瞬間。オーブの後光が瞬く
        f.SetVoiceStatus("聞いています…");
    }

    public void OnRecording()
    {
        Busy = true;
        f.Voice.SetCommandPhase(VoiceVisualState.Listening);
        f.Parking.ShowForCall();   // 合言葉の経路。待機の通話用のまま
        f.SetVoiceStatus("録音中");
    }

    public void Clear()
    {
        Busy = false;
        f.Voice.SetCommandPhase(null);
        f.SetVoiceStatus("");
    }

    public async Task OnRecordedAsync(WakeWordListener.RecordedUtterance utterance,
        WakeWordListener wake, bool? useCallOverride = null, int probe = 0, bool skipJs = false)
    {
        var started = Environment.TickCount64;
        if (f.S.VoiceChimeEnabled) WakeChime.PlayHeard(f.S.VoiceChimeVolumePercent);
        Busy = true;
        wake.SuppressCommands = true;
        f.Parking.ShowForCall();
        // 実際に待っている区間（整音・通話の開始・文字起こし・送信）
        f.Voice.SetCommandPhase(VoiceVisualState.Thinking);
        f.SetVoiceStatus("考えています…");
        void End() { Busy = false; wake.SuppressCommands = false; f.Voice.SetCommandPhase(null); f.SetVoiceStatus(""); }
        void Fail()
        {
            Busy = false; wake.SuppressCommands = false; f.Voice.SetCommandPhase(null);
            if (f.S.VoiceChimeEnabled) WakeChime.PlayFailed(f.S.VoiceChimeVolumePercent);
            f.SetVoiceStatus("聞き取れませんでした");
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                f.Ui.Send(() => { if (f.VoiceStatus == "聞き取れませんでした") f.SetVoiceStatus(""); });
            });
            f.NoteWakeState();
        }

        try
        {
            if (!await f.Chat.WaitReadyAsync()) { Log.Write("command failed: WebView2 が用意できない"); Fail(); return; }

            // 離れた声の水準を整える。静かな区間を沈めてから全体を1つの
            // 倍率で持ち上げるので、ノイズを一緒に上げない
            var norm = AudioNormalize.Apply(utterance.Pcm);
            Log.Write($"command normalize gain={norm.Gain:0.0} peak={norm.PeakBefore:0.000}->{norm.PeakAfter:0.000} noiseRms={norm.NoiseRms:0.0000}");

            if (useCallOverride ?? f.S.VoiceCommandUseCall)
            {
                if (await TryCallVoiceAsync(utterance, norm.Pcm, wake, probe, skipJs))
                {
                    End();
                    f.NoteWakeState();
                    return;
                }
                Log.Write("command: 通話が立たなかったので文字送信へ落とす");
                await Task.Delay(1800);   // 元のチャットへの復帰が落ち着くまで
                if (!await f.Chat.WaitReadyAsync()) { Fail(); return; }
                f.NoteWakeState();
            }

            // 速くするのは音の側（ピッチ保持の WSOLA）。公式側は流した音の
            // 長さぶんだけ待たされるので、長い発話ほどここが効く
            var seconds = utterance.Pcm.Length / 32000.0;
            var factor = TimeStretch.FactorFor(seconds, Math.Clamp(f.S.VoiceCommandMaxSpeed, 1.0, 2.5));
            var result = await f.Inject.InjectAsync(TimeStretch.Wav(TimeStretch.Speed(norm.Pcm, factor)));
            Log.Write($"command inject ok={result.Ok} reason={result.Reason} speechSec={seconds:0.0} "
                    + $"factor={factor:0.00} audioMs={result.AudioMs} transcribeMs={result.TranscribeMs} "
                    + $"chars={result.Text.Length} {utterance.Describe}" + (result.Ok ? "" : " " + result.Diag));

            if (!result.Ok) { Fail(); return; }   // 下書きがある回は入力欄をそのままにする

            var text = WakeText.Strip(result.Text);
            if (text.Length == 0) { await f.Composer.ActAsync("clear"); End(); return; }

            var wanted = "[音声命令] " + text;
            if (VoiceRuntime.ComposerEnabled && VoiceRuntime.PendingForSend() is { } snapshot)
                wanted += "\n" + VoiceRuntime.Services.Snapshot.Line(snapshot);
            var written = await f.Composer.SetTextAsync(wanted, result.Text);
            Log.Write($"command composer ok={written.Ok} {written.Reason}");
            // 書き込みに転んでも発話は元のまま入力欄にある。状態は中継へ書いてある

            VoiceRuntime.NoteUtteranceSent("wake-command");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var sent = await f.Composer.ActAsync("send");
                if (sent.Reason == "empty") { End(); f.NoteWakeState(); return; }
                if (!sent.Ok) { Fail(); return; }
                // 送れたかどうかは入力欄が空になったことで確かめる
                var deadline = Environment.TickCount64 + 2000;
                while (Environment.TickCount64 < deadline)
                {
                    await Task.Delay(200);
                    if ((await f.Composer.ActAsync("state")).Text.Length == 0)
                    {
                        Log.Write($"command sent detectToSentMs={Environment.TickCount64 - utterance.DetectedWallMs} endToSentMs={Environment.TickCount64 - started}");
                        End(); f.NoteWakeState(); return;
                    }
                }
            }
            Fail();
        }
        catch (Exception ex)
        {
            Log.Write("command failed: " + ex.Message);
            Fail();
        }
    }

    /// <summary>
    /// 通話を始めて発話を聞かせる。発話が渡ったときだけ true。速度は等速。
    /// ピッチ保持で速くするのは文字経路の話で、通話の聞き取りは人の会話の
    /// 速さを前提にしている。ストリームは差し替えず、録音の間だけ実マイク
    /// 側のゲインを落として、終わったらフェードで戻す（CallVoice 側）。
    /// </summary>
    async Task<bool> TryCallVoiceAsync(WakeWordListener.RecordedUtterance utterance, byte[] pcm,
        WakeWordListener wake, int probe = 0, bool skipJs = false)
    {
        wake.Stop(unloadModel: false, "call-voice");   // 言い直しでもう1回発火させない
        await f.Inject.DisarmAsync();
        f.CallVoice.Queue(new CallVoice.PendingCallVoice(TimeStretch.Wav(pcm),
            Math.Clamp(f.S.CallMicGainPercent, 50, 600) / 100.0,
            Math.Clamp(f.S.CallReplyVolumePercent, 50, 400) / 100.0, probe, skipJs));
        if (!await f.Call.StartAsync("wake-command", _wakeInFront))
        {
            f.CallVoice.Clear();
            return false;
        }
        if (probe > 0 || skipJs)
        {
            await Task.Delay(20000);
            Log.Write($"call voice diagnostic probe={probe} skipJs={skipJs} callActive={f.Call.Active}");
            return true;
        }
        var outcome = await f.CallVoice.OutcomeAsync();
        Log.Write($"call voice played={outcome.Played} trigger={outcome.Reason} pcmMs={pcm.Length * 1000L / 32000} {utterance.Describe}");
        if (outcome.Played)
            VoiceRuntime.NoteUtteranceSent("wake-call");
        return outcome.Played;
    }
}
