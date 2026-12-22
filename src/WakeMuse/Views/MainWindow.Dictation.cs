using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WakeMuse.Core;
using WakeMuse.Features;

namespace WakeMuse.Views;

/// <summary>
/// 下部中央の左、音声入力のボタン（2026-12-22 作者決定）。
/// Muse は喋らない。押すと録音、もう一度押すと文字起こしが今見ている
/// チャットの入力欄へ入って送信待ち、さらにもう一度で送信、長押し
/// 600ms で取り消し。状態の遷移はマイクボタンで実証済みの
/// 形をそのまま持ってきて、見た目だけ Aura の丸ボタンに合わせた。
/// 状態と手順は機能側（Features/Dictation.cs）にあり、ここは顔と
/// 押し方だけを持つ。
/// </summary>
public sealed partial class MainWindow
{
    DictationState Dict => _app.State.Dictation;
    readonly AuraButton _dictationButton = new(BarLayout.CallSize, 24);
    readonly Grid _dictationFace = new();
    readonly AuraIcon _dictMic = new("mic", 24);
    readonly AuraIcon _dictMicOff = new("mic", 24); // 押せない顔。斜線は引かず色を落とすだけ
    readonly AuraIcon _dictStop = new("stop-square", 20);
    readonly AuraIcon _dictSpinner = new("spinner", 24);
    readonly AuraIcon _dictSend = new("send", 24);
    readonly RotateTransform _dictSpin = new();
    readonly TextBlock _dictSeconds = new();
    readonly TextBlock _dictBang = new();
    readonly Border _dictGaugeTrack = new();
    readonly Border _dictGauge = new();
    DispatcherTimer? _dictTick, _dictHoldTimer;
    long _dictPressMs;
    bool _dictHoldFired, _dictPressDead;
    DictationState _dictPressState;

    Border BuildDictationButton()
    {
        foreach (var icon in new[] { _dictMic, _dictMicOff, _dictStop, _dictSend })
        {
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            _dictationFace.Children.Add(icon);
        }
        _dictSpinner.HorizontalAlignment = HorizontalAlignment.Center;
        _dictSpinner.VerticalAlignment = VerticalAlignment.Center;
        _dictSpinner.RenderTransform = _dictSpin;
        _dictSpinner.RenderTransformOrigin = new Point(0.5, 0.5);
        _dictationFace.Children.Add(_dictSpinner);
        // 録音の経過だけは数字を置く。説明でも注記でもなく、今の状態だ
        _dictSeconds.FontSize = 10.5;
        _dictSeconds.FontWeight = FontWeights.SemiBold;
        _dictSeconds.Foreground = Brushes.White;
        _dictSeconds.HorizontalAlignment = HorizontalAlignment.Center;
        _dictSeconds.VerticalAlignment = VerticalAlignment.Bottom;
        _dictSeconds.Margin = new Thickness(0, 0, 0, 4);
        _dictStop.Margin = new Thickness(0, 0, 0, 10);
        _dictationFace.Children.Add(_dictSeconds);
        _dictBang.Text = "!";
        _dictBang.FontSize = 22;
        _dictBang.FontWeight = FontWeights.SemiBold;
        _dictBang.Foreground = Theme.RedLine;
        _dictBang.HorizontalAlignment = HorizontalAlignment.Center;
        _dictBang.VerticalAlignment = VerticalAlignment.Center;
        _dictationFace.Children.Add(_dictBang);
        // 長押しの進みは下辺の細いバー。色は状態の色で、送信待ちは青系
        _dictGauge.Height = 4;
        _dictGauge.CornerRadius = new CornerRadius(2);
        _dictGauge.HorizontalAlignment = HorizontalAlignment.Left;
        _dictGaugeTrack.Height = 4;
        _dictGaugeTrack.Width = 32;
        _dictGaugeTrack.CornerRadius = new CornerRadius(2);
        _dictGaugeTrack.Background = Theme.Frozen(Color.FromArgb(40, 255, 255, 255));
        _dictGaugeTrack.HorizontalAlignment = HorizontalAlignment.Center;
        _dictGaugeTrack.VerticalAlignment = VerticalAlignment.Bottom;
        _dictGaugeTrack.Margin = new Thickness(0, 0, 0, 3);
        _dictGaugeTrack.Visibility = Visibility.Collapsed;
        _dictGaugeTrack.Child = _dictGauge;
        _dictationFace.Children.Add(_dictGaugeTrack);
        _dictationButton.AddContent(_dictationFace);

        _dictationButton.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _dictPressMs = Environment.TickCount64;
            _dictPressState = Dict;   // 長押しの意味は押し始めで固定
            _dictHoldFired = false; _dictPressDead = false;
            _dictationButton.CaptureMouse();
            // 待機からの開始は押し下げた瞬間に始める。離すまで待つ理由が
            // 無く、その分だけ録音の頭が切れて体感も重くなる。開始中の
            // もう1回押しは、録音が立ったらすぐ止める約束として覚える
            if (DictationRules.Tap(_dictPressState, S.Muted, _app.State.CallBusy)
                == DictationTap.Start)
            {
                _dictPressDead = true;
                _app.TapDictation();
                return;
            }
            if (_dictPressState == DictationState.Starting)
            { _app.StopDictationWhenReady(); _dictPressDead = true; return; }
            if (!DictationRules.CanCancel(_dictPressState)) return;
            _dictGaugeTrack.Visibility = Visibility.Visible;
            _dictGauge.Width = 0;
            _dictHoldTimer ??= MakeDictHoldTimer();
            _dictHoldTimer.Start();
        };
        _dictationButton.MouseMove += (_, e) =>
        {
            if (!_dictationButton.IsMouseCaptured || _dictHoldFired) return;
            var at = e.GetPosition(_dictationButton);
            if (at.X < -6 || at.Y < -6 || at.X > _dictationButton.Width + 6
                || at.Y > _dictationButton.Height + 6)
            {
                _dictPressDead = true;      // 外へ滑り出したら取り消し
                StopDictHold();
            }
        };
        _dictationButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _dictationButton.ReleaseMouseCapture();
            StopDictHold();
            if (!_dictPressDead && !_dictHoldFired) _app.TapDictation();
        };
        RefreshDictation();
        return _dictationButton;
    }

    DispatcherTimer MakeDictHoldTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        t.Tick += (_, _) =>
        {
            var progress = (Environment.TickCount64 - _dictPressMs)
                / (double)DictationRules.LongPressMs;
            if (progress < 1) { _dictGauge.Width = 32 * Math.Clamp(progress, 0, 1); return; }
            _dictHoldFired = true;
            StopDictHold();
            _app.CancelDictation(_dictPressState);
        };
        return t;
    }

    void StopDictHold()
    {
        _dictHoldTimer?.Stop();
        _dictGaugeTrack.Visibility = Visibility.Collapsed;
        _dictGauge.Width = 0;
    }

    void RefreshDictation()
    {
        var s = _app.State;
        var state = s.Dictation;
        var blocked = DictationRules.Blocked(state, s.Muted, s.CallBusy);
        // 色は BarPalette（表は docs/bar-colors.md）。音声入力は青で、
        // 青緑のオーブと色相が割れる。録音中も赤くはしない。赤は
        // 止める物だけに残してあって、録音中は青が一番強く呼吸して
        // 白い四角と経過時間が出る。動くのは実際に何かが起きている
        // 間だけで、送信待ちのように人の操作を待つ顔は明滅させない
        var face = blocked
            ? BarPalette.Blocked
            : state switch
            {
                DictationState.Recording => BarPalette.DictRecording,
                DictationState.SendReady or DictationState.Sending =>
                    BarPalette.DictSend,
                DictationState.Transcribing or DictationState.Starting =>
                    BarPalette.DictWaiting,
                DictationState.Failed => BarPalette.DictFailed,
                _ => BarPalette.DictIdle,
            };
        _dictationButton.SetFace(face, pulse: !blocked && state is
            DictationState.Recording or DictationState.Starting
            or DictationState.Transcribing or DictationState.Sending,
            transitionMs: 120);
        _dictationButton.InteractionEnabled = !blocked;
        _dictationButton.Cursor = blocked ? Cursors.Arrow : Cursors.Hand;
        _dictMic.SetBrush(Brushes.White);
        _dictMicOff.SetBrush(Theme.Faint);
        // 色の付いた球の上では白。琥珀の輪を琥珀の球に置くと消える
        _dictStop.SetBrush(Brushes.White);
        _dictSpinner.SetBrush(Brushes.White);
        _dictSend.SetBrush(Brushes.White);
        _dictGauge.Background = Theme.Frozen(BarPalette.ColorOf("DictRecording"));
        if (state == DictationState.Recording) ShowDictationSeconds(s);
        static void Show(UIElement el, bool on) =>
            el.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Show(_dictMic, state == DictationState.Idle && !blocked);
        Show(_dictMicOff, blocked);
        Show(_dictStop, state == DictationState.Recording);
        Show(_dictSeconds, state == DictationState.Recording);
        Show(_dictSpinner, state is DictationState.Starting
            or DictationState.Transcribing or DictationState.Sending);
        Show(_dictSend, state == DictationState.SendReady);
        Show(_dictBang, state == DictationState.Failed && !blocked);
    }

    /// <summary>状態が変わった合図で顔を替え、動きの要る間だけ刻む。</summary>
    void OnDictationChanged()
    {
        RefreshDictation();
        _dictTick ??= MakeDictTick();
        if (Dict is DictationState.Recording or DictationState.Starting
            or DictationState.Transcribing or DictationState.Sending) _dictTick.Start();
        else _dictTick.Stop();
    }

    void ShowDictationSeconds(AppState s)
    {
        var sec = (int)((Environment.TickCount64 - s.DictationSinceMs) / 1000);
        var text = $"{sec / 60}:{sec % 60:00}";
        if (_dictSeconds.Text != text) _dictSeconds.Text = text;
    }

    DispatcherTimer MakeDictTick()
    {
        // 輪の回転が段にならない周期。録音中と待ちの間だけ回り、
        // 待機と送信待ちでは OnDictationChanged が止める
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        t.Tick += (_, _) =>
        {
            var s = _shown;
            if (s.Dictation == DictationState.Recording) ShowDictationSeconds(s);
            if (s.Dictation is DictationState.Starting or DictationState.Transcribing
                or DictationState.Sending)
                _dictSpin.Angle = Environment.TickCount64 % 900 / 900.0 * 360;
        };
        return t;
    }
}
