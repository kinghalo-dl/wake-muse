using System.Text.Json;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 声の状態。聞いている・考えている・話している、とその水準を決める。
/// 描き方とタイマーは見た目側（MainWindow.Aura.cs）が持つ。
///
/// 状態は全部、実際に取れている信号から決める（判定の本体は Core の
/// Aura.cs）。ホームでは合言葉リスナーの水準、通話中は公式カードの
/// 裏で前から動いているアナライザ（相手トラックと実マイク）の水準を
/// 読む。公式側のターン確定そのものは取れないので、「考え中」は
/// 自分の発話が終わって返事が始まるまでの区間と、命令の処理中に限る。
/// </summary>
internal sealed class VoiceIndicator(FeatureContext f)
{
    readonly CallTurnTracker _turn = new();
    VoiceVisualState? _commandPhase;
    long _flashAtMs;
    bool _levelPollInFlight;
    double _callMicDisplay, _callRemoteDisplay;
    string _callJsPhase = "";
    // 実機確認だけの口。声が最大の絵は本物の声では狙って作れないので、
    // test-glow.request で数秒だけ水準を最大に固定する
    long _testGlowUntil;
    VoiceVisualState _testGlowState = VoiceVisualState.Speaking;

    public VoiceState State
    {
        get
        {
            var state = Current();
            return new VoiceState
            {
                State = state, Flash = FlashAmount(), Level = Level(state),
                CallActive = f.Call.Active,
            };
        }
    }

    /// <summary>今の状態に合う声の大きさ（0〜1）。</summary>
    double Level(VoiceVisualState state) =>
        Environment.TickCount64 < _testGlowUntil ? 1.0 : state switch
        {
            VoiceVisualState.Listening => f.Call.Active
                ? _callMicDisplay : f.Listener.UiLevel,
            VoiceVisualState.Speaking => _callRemoteDisplay,
            _ => 0,
        };

    public void ResetCall() { _turn.Reset(); _callJsPhase = ""; }

    public void TestGlow(VoiceVisualState state, int ms)
    {
        _testGlowState = state;
        _testGlowUntil = Environment.TickCount64 + ms;
        f.Raise(AppPart.Voice);
    }

    public void SetCommandPhase(VoiceVisualState? phase)
    {
        _commandPhase = phase;
        f.Raise(AppPart.Voice);
    }

    /// <summary>合言葉を拾った瞬間。オーブの後光が青緑に瞬いて、600ms で戻る。
    /// 光源はオーブ1つなので、瞬くのはオーブだけだ（2026-12-22）。</summary>
    public void Flash()
    {
        _flashAtMs = Environment.TickCount64;
        f.Raise(AppPart.Voice);
    }

    /// <summary>瞬きの強さ。拾った瞬間が1で、600ms で0へ戻る。</summary>
    double FlashAmount()
    {
        var age = Environment.TickCount64 - _flashAtMs;
        return _flashAtMs == 0 || age >= 600 ? 0 : 1 - age / 600.0;
    }

    VoiceVisualState Current()
    {
        if (Environment.TickCount64 < _testGlowUntil) return _testGlowState;
        if (f.Call.Active)
        {
            var s = _turn.State;
            // 公式側でミュートしている間、自分の声は相手へ届かない。
            // 実マイクのアナライザは取得の手前にあるので水準自体は出るが、
            // それを聞き取りとして見せると嘘になる。相手が喋っている回
            // だけは発話中が勝ち、斜線はオーブに残る
            if (f.Call.Muted == true && s != VoiceVisualState.Speaking)
                return VoiceVisualState.Muted;
            // 録った発話を流している間は聞き取り。水準は再生側から取れている
            if (_callJsPhase == "playing" && s is VoiceVisualState.InCall or VoiceVisualState.Thinking)
                return VoiceVisualState.Listening;
            // 命令の処理がまだ続いている回は、静けさより考え中を先に出す
            if (s == VoiceVisualState.InCall && _commandPhase == VoiceVisualState.Thinking)
                return VoiceVisualState.Thinking;
            return s;
        }
        if (f.Call.Starting) return VoiceVisualState.Thinking;
        if (_commandPhase is { } phase) return phase;
        // アプリ側のミュートは合言葉の取得停止で、通話の外だけの顔だ
        if (f.S.Muted) return VoiceVisualState.Muted;
        if (Environment.TickCount64 < f.Listener.UiVoicedUntilMs)
            return VoiceVisualState.Listening;
        return VoiceVisualState.Idle;
    }

    /// <summary>通話の水準を1回読む。読むのは数字2つだけの軽いスクリプトだ。</summary>
    public async Task PollCallLevelsAsync()
    {
        if (_levelPollInFlight || f.CallPage.Core is null) return;
        _levelPollInFlight = true;
        try
        {
            var raw = await f.CallPage.Core!.ExecuteScriptAsync(
                "(() => { const s = window.__museCallVoice;"
                + " return s && s.levels ? JSON.stringify({ mic: s.levels.mic || 0,"
                + " remote: s.levels.remote || 0, phase: s.phase || '' }) : ''; })()");
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            if (inner.Length == 0) return;
            using var doc = JsonDocument.Parse(inner);
            var r = doc.RootElement;
            double D(string n) => r.TryGetProperty(n, out var v)
                && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            var mic = D("mic");
            var remote = D("remote");
            _callJsPhase = r.TryGetProperty("phase", out var p) ? p.GetString() ?? "" : "";
            _turn.Observe(Environment.TickCount64, mic, remote);
            _callMicDisplay = AuraLevels.FromRatio(mic, _turn.MicThreshold);
            _callRemoteDisplay = AuraLevels.FromRemoteRms(remote);
        }
        catch { /* 読み直しの最中など。次の回で拾う */ }
        finally { _levelPollInFlight = false; }
    }
}
