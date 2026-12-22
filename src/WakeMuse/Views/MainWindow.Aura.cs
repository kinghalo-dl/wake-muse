using System.Windows;
using System.Windows.Threading;
using WakeMuse.Core;
using WakeMuse.Features;

namespace WakeMuse.Views;

/// <summary>
/// 声の見た目の駆動。窓の割り振りは MainWindow.Layout.cs。
///
/// 何を見せるかは機能側（Features/VoiceIndicator.cs）が決めて、
/// AppHub.Voice で届く。ここは描くだけだ。
///
/// 常駐アプリなので、待機とミュートではタイマー自体を止める。声が
/// 来たときにリスナーが1回だけ起こし、静かになればタイマーが自分で
/// 止まる。窓が隠れている間も回さない。
/// </summary>
public sealed partial class MainWindow
{
    readonly VoiceStrip _voiceStrip = new();
    readonly LevelSmoother _levelSmoother = new();
    DispatcherTimer? _auraTimer;
    int _auraTick;
    bool AuraNeedsTimer(VoiceState s) => IsVisible
        // 通話中はミュートでも回す。相手の声と水準の読み取りが続くためだ
        && (s.CallActive
            || s.State is VoiceVisualState.Listening or VoiceVisualState.Thinking
              or VoiceVisualState.Speaking or VoiceVisualState.InCall
            || s.Flash > 0);

    internal void UpdateAura()
    {
        var s = _app.Voice;
        _voiceStrip.SetState(s.State);
        _voiceStrip.Flash = s.Flash;
        _frame.SetState(s.State);
        if (AuraNeedsTimer(s))
        {
            _auraTimer ??= MakeAuraTimer();
            if (!_auraTimer.IsEnabled) _auraTimer.Start();
        }
        else
        {
            _auraTimer?.Stop();
            _levelSmoother.Reset();
            _voiceStrip.InvalidateVisual();
        }
    }

    DispatcherTimer MakeAuraTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        t.Tick += (_, _) =>
        {
            if (!IsVisible) { t.Stop(); return; }
            // 通話の水準は 120ms ごと。JS 側は 60ms で更新していて、
            // ここで読むのは数字2つだけの軽いスクリプトだ
            if (_app.Voice.CallActive && ++_auraTick % 3 == 0) _app.PollCallLevels();
            var s = _app.Voice;
            _voiceStrip.SetState(s.State);
            _voiceStrip.Phase = Environment.TickCount64 % 1600 / 1600.0;
            _voiceStrip.Flash = s.Flash;
            _voiceStrip.SetLevel(_levelSmoother.Next(s.Level, 40));
            _frame.SetState(s.State);
            if (!AuraNeedsTimer(s))
            {
                t.Stop();
                _levelSmoother.Reset();
                _voiceStrip.SetState(s.State);
                _voiceStrip.InvalidateVisual();
            }
        };
        return t;
    }
}
