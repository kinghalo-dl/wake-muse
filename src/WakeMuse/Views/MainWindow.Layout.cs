using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WakeMuse.Core;
using WakeMuse.Features;
using WakeMuse.Services;

namespace WakeMuse.Views;

/// <summary>
/// 窓の割り振り（2026-12-22 作者案）。左はずっとチャットで、右が通話
/// 専用だ。通話のたびに右へチャットをもう1枚読み直していた前の形は、
/// その読み込みが WebRTC の接続と同じ数秒に重なっていた。右を通話
/// 専用として待機させておけば、通話の瞬間に読み直すものが無い
/// （待機先の決め方は Features/Standby.cs）。
///
/// 動きは回によらず同じだ。通話が始まれば左のチャットが半分に縮んで
/// 右に通話が出て、終わればチャットが全幅へ戻る。見ているチャット
/// からの回も、バックグラウンドからの回も、追従が間に合わず右の
/// 遷移を待つ回も同じで、待ちは覆いの下で済ませる。右の面は覆いが
/// 掛かったまま出るので、チャットが2枚並んで見える間は無い。
/// 覆いを外すのはアバターだけの形が確かめられた瞬間で、公式カードが
/// 先に見える間は無い（規則は Core の CallReveal）。
///
/// 窓自体は通話で動かさない。動かすのは、狭い窓でパネルを押された
/// 回だけだ。高さの余りは余白になる。アバターは画面側が元の縦横比を
/// 守って中央に置くので、窓側で列の高さを切り詰めたりしない。
/// </summary>
public sealed partial class MainWindow
{
    readonly CallLayout _callLayout = new();
    double _callOuterW, _callOuterH;
    double _sizeLogW, _sizeLogH;
    bool _appSizing;
    // 通話の開始から終了まで。開始中も含む（割るのは開始の瞬間）
    bool _callLayoutEngaged;
    // 右の面は2枚（主と、今見ているチャットのコピー）。_callWeb は
    // 今出ている方を指す。残りの道具（静止画の寸法、下地の色）は
    // 出ている面に対して効けばよいので、こちらだけを見る
    WebView2? _callWeb;
    WebView2? _callWebPrimary;
    WebView2? _callWebMirror;
    DispatcherTimer? _avatarRelayoutTimer;
    DispatcherTimer? _railSyncTimer;
    long _lastSizeAt, _lastRailSyncAt;
    DispatcherTimer MakeRailSyncTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        t.Tick += (_, _) => { t.Stop(); _ = SyncPageLookAsync(scan: true, "resized");
            // 次の起動の絵は、今の大きさで撮った物でないと使えない
            if (_shown.ChatSettled) ScheduleRestoreFrameCapture("resized", 1200);
        };
        return t;
    }

    double WindowWidthNow() => ActualWidth > 0 ? ActualWidth : Width;

    /// <summary>
    /// 起動時の大きさと、940 幅への1回だけの移行。窓の実体ができてから
    /// 行うのは、保存されていた位置のモニターの作業領域で判断するためだ。
    /// 主モニターの領域で寄せると、横のモニターに置いてあった窓が
    /// 黙って主モニターへ引っ越してしまう。
    /// </summary>
    void ApplyStartupGeometry()
    {
        var work = AuraFrame.WorkArea(this);
        var left = double.IsFinite(Left) ? Left : work.Left + (work.Width - Width) / 2;
        var top = double.IsFinite(Top) ? Top : work.Top + (work.Height - Height) / 2;
        var migrate = !S.WideLayoutMigrated;
        var r = StartupGeometry.Resolve(
            new ExpansionGeometry.Rect(left, top, Width, Height), work, migrate);
        ApplyAppGeometry(r.Left, r.Top, r.Width, r.Height);
        if (!migrate) return;
        // 印と大きさを一緒に保存する。印だけ先に残ると、次に開く前に
        // 落ちた回に、狭い窓のまま移行済みになってしまう
        _app.Edit(s =>
        {
            s.WideLayoutMigrated = true;
            s.WindowLeft = r.Left; s.WindowTop = r.Top;
            s.WindowWidth = r.Width; s.WindowHeight = r.Height;
        });
        Log.Write($"window: wide layout migration {r.Width:0}x{r.Height:0} "
                + $"at {r.Left:0},{r.Top:0} work={work.Width:0}x{work.Height:0}");
    }


    /// <summary>
    /// 通話の開始で呼ぶ。ここで割る。左のチャットが縮んで、右は覆いの
    /// 掛かった面で出る。右が行き先のチャットを持っている回はこのまま
    /// 電話ボタンへ進み、持っていない回は覆いの下で遷移を待つ。
    /// どちらでも見える動きは同じだ。
    /// </summary>
    (double W, double H) OuterNow() =>
        (ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

    void ApplyAppGeometry(double left, double top, double width, double height)
    {
        _appSizing = true;
        try { Left = left; Top = top; Width = width; Height = height; }
        finally { _appSizing = false; }
    }

    void NoteCallOuterTransition(string when, double beforeW, double beforeH)
    {
        var (w, h) = OuterNow();
        if (!CallInvariants.CallTransitionKeepsOuter(beforeW, beforeH, w, h))
            Log.Write(CallMeasureLog.OuterTransition(when, "app", beforeW, beforeH, w, h));
        _callOuterW = w;
        _callOuterH = h;
        _sizeLogW = w;
        _sizeLogH = h;
    }

    void PrepareCallLayout()
    {
        HideRestoreFrame("call-layout");
        var (beforeW, beforeH) = OuterNow();
        if (CallInvariants.SizeChangedBetweenCalls(_callOuterW, _callOuterH, beforeW, beforeH))
            Log.Write(CallMeasureLog.BetweenCalls(_callOuterW, _callOuterH, beforeW, beforeH));
        _callLayoutEngaged = true;
        var w = WindowWidthNow();
        var plan = _callLayout.Begin(w);
        Log.Write($"call layout: window={w:0} muse={plan.MuseWidth:0} "
                + (plan.ChatVisible ? $"chat={plan.ChatWidth:0}" : "chat=folded (narrow)"));
        AnimateCallPlan(plan);
        NoteCallOuterTransition("start", beforeW, beforeH);
    }

    /// <summary>
    /// 通話の終わりと、始まらなかった回。チャット全幅へ戻す。右の
    /// ページは空へ戻さない。終わった通話のチャットを持ったまま
    /// 幅0で待機し、待機先が同じなら次の通話も読み直しなしで始まる。
    /// </summary>
    void ExitCallLayout()
    {
        if (!_callLayoutEngaged) return;
        var (beforeW, beforeH) = OuterNow();
        _callLayoutEngaged = false;
        _avatarRelayoutTimer?.Stop();
        // 終わる瞬間が一番厳しかった（2026-12-22 作者）。右を
        // 滑らかに畳んで、左はその分だけ少しずつ戻る
        AnimateRightWidth(0, () =>
        {
            _leftPane.Visibility = Visibility.Visible;
            _leftColumn.Width = new GridLength(1, GridUnitType.Star);
            _rightColumn.Width = new GridLength(0);
            LayoutBar();
            NoteCallOuterTransition("end", beforeW, beforeH);
        });
        NoteCallOuterTransition("end", beforeW, beforeH);
        LayoutBar();
    }

    DispatcherTimer? _layoutTimer;
    double _layoutFrom, _layoutTo; long _layoutAt; Action? _layoutDone;

    void AnimateCallPlan(CallLayout.Plan plan)
    {
        var w = WindowWidthNow();
        var target = plan.ChatVisible ? Math.Max(0, plan.MuseWidth - 1.5) : w;
        _leftPane.Visibility = Visibility.Visible;
        _callPane.Visibility = Visibility.Visible;
        _leftColumn.Width = new GridLength(1, GridUnitType.Star);
        AnimateRightWidth(target, () => ApplyCallPlan(plan));
    }

    void AnimateRightWidth(double target, Action done)
    {
        _layoutFrom = _rightColumn.ActualWidth;
        _layoutTo = target; _layoutDone = done; _layoutAt = Environment.TickCount64;
        if (Math.Abs(target - _layoutFrom) < 2) { done(); return; }
        if (_layoutTimer is null)
        {
            _layoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _layoutTimer.Tick += (_, _) =>
            {
                var t = (Environment.TickCount64 - _layoutAt) / AuraMotion.LayoutMs;
                if (t >= 1)
                {
                    _layoutTimer!.Stop();
                    _rightColumn.Width = new GridLength(_layoutTo);
                    var d = _layoutDone; _layoutDone = null; d?.Invoke();
                    return;
                }
                _rightColumn.Width = new GridLength(_layoutFrom
                    + (_layoutTo - _layoutFrom) * AuraMotion.EaseInOutCubic(t));
            };
        }
        _layoutTimer.Start();
    }

    void ApplyCallPlan(CallLayout.Plan plan)
    {
        if (plan.ChatVisible)
        {
            // 右の通話は配分上のミューズ幅に固定し、左のチャットが残りを
            // 全部受ける。チャットは読める幅が要るが、ミューズは
            // 小さくてもミューズだ、という配分の考え方そのままだ
            _leftPane.Visibility = Visibility.Visible;
            _leftColumn.Width = new GridLength(1, GridUnitType.Star);
            _rightColumn.Width = new GridLength(Math.Max(0, plan.MuseWidth - 1.5));
        }
        else
        {
            // 狭い窓と手で畳んだ回。左のチャットは畳むだけで、ページは
            // そのまま生きている。開き直せば読み直しなしで戻る
            _leftPane.Visibility = Visibility.Collapsed;
            _leftColumn.Width = new GridLength(0);
            _rightColumn.Width = new GridLength(1, GridUnitType.Star);
        }
        _callPane.Visibility = Visibility.Visible;
        // バーは全幅なので列の配分では動かない。ここはパネルの
        // 塗りを新しい状態へ揃える分だ
        LayoutBar();
    }

    /// <summary>
    /// WM_SIZE の時点で配分を合わせる。WPF の SizeChanged は描き直しの
    /// 後ろに来ることがあり、速いリサイズでは前の配分のまま1フレーム
    /// 出て、境目に隙間が見えた。ここで列だけ先に動かしておく。
    /// </summary>
    internal void HookSizeMessage()
    {
        if (System.Windows.Interop.HwndSource.FromHwnd(
                new System.Windows.Interop.WindowInteropHelper(this).Handle) is not { } src) return;
        src.AddHook(OnSizeHook);
    }

    IntPtr OnSizeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0005 && _callLayoutEngaged)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
            var w = ((long)lParam & 0xFFFF) / (dpi <= 0 ? 1 : dpi);
            if (w > 0) ApplyCallPlan(_callLayout.Resize(w));
        }
        return IntPtr.Zero;
    }

    void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var (nowW, nowH) = OuterNow();
        if (_sizeLogW > 0 && !CallInvariants.OuterSizeUnchanged(_sizeLogW, _sizeLogH, nowW, nowH))
            Log.Write(CallMeasureLog.WindowSize(_appSizing ? "app" : "user",
                _sizeLogW, _sizeLogH, nowW, nowH, _callLayoutEngaged));
        _sizeLogW = nowW;
        _sizeLogH = nowH;
        _layoutTimer?.Stop(); _layoutDone = null;   // 掴んでいる間は即時が正解
        foreach (var g in _resizeGrips) g.BringToFront();
        // 幅が変わるとページの列自体が出入りする。2秒の読み直しを
        // 待つと、その間だけ線と中央が前の幅の姿で残る
        _lastSizeAt = Environment.TickCount64;
        // 掴んでいる間も線を遅れて追いかけさせない。読み直しを
        // 90msで間引いて即時に回し、離した後の1回で整える
        if (Environment.TickCount64 - _lastRailSyncAt > 90)
        { _lastRailSyncAt = Environment.TickCount64; _ = SyncPageLookAsync(scan: true, "resize"); }
        _railSyncTimer ??= MakeRailSyncTimer();
        _railSyncTimer.Stop(); _railSyncTimer.Start();
        if (!_callLayoutEngaged || WindowState == WindowState.Minimized) return;
        var was = _callLayout.ChatOpen;
        var plan = _callLayout.Resize(e.NewSize.Width);
        ApplyCallPlan(plan);
        if (was != plan.ChatVisible)
            Log.Write($"call layout: chat {(plan.ChatVisible ? "restored" : "auto-folded")} "
                    + $"window={e.NewSize.Width:0} muse={plan.MuseWidth:0}");
        ScheduleAvatarRelayout();
    }

    /// <summary>
    /// 窓を引っ張った後、アバターの大きさを早めに合わせ直す。画面側は
    /// 通話の見張りが 700ms ごとに当て直すので放っても追いつくが、
    /// 引っ張っている間だけ絵が置いていかれる。止まってから1回だけ。
    /// </summary>
    void ScheduleAvatarRelayout()
    {
        if (!_app.State.CallActive) return;
        _avatarRelayoutTimer ??= MakeAvatarRelayoutTimer();
        _avatarRelayoutTimer.Stop();
        _avatarRelayoutTimer.Start();
    }

    DispatcherTimer MakeAvatarRelayoutTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            _app.RelayoutCall();
        };
        return t;
    }

    /// <summary>
    /// 下部右端のパネル。畳むのは左のチャットだ。ページは残るので、
    /// 開き直してもスクロールは飛ばず、発話もその場で映ったまま
    /// （2026-12-22 実機で、自分の発話の文字起こしと返事の両方が
    /// 読み直していないページへそのまま出ることを確認した）。
    /// 手で畳んだ回は窓を広げても勝手に戻さず、狭い窓で押されたら
    /// 作業領域に入る範囲で 640 まで広げてから開く。
    /// </summary>
    void ToggleChatPane()
    {
        if (!_app.State.CallActive || !_callLayoutEngaged) return;
        if (_callLayout.ChatOpen)
        {
            _callLayout.FoldManually();
            AnimateCallPlan(_callLayout.Current(WindowWidthNow()));
        }
        else
        {
            var w = WindowWidthNow();
            if (w < CallLayout.FoldBelow && WindowState == WindowState.Normal)
            {
                var current = new ExpansionGeometry.Rect(Left, Top, w,
                    ActualHeight > 0 ? ActualHeight : Height);
                var target = ExpansionGeometry.WidenTo(
                    current, AuraFrame.WorkArea(this), CallLayout.FoldBelow);
                ApplyAppGeometry(target.Left, Top, target.Width,
                    ActualHeight > 0 ? ActualHeight : Height);
                w = target.Width;
                Log.Write($"call layout: widened to {w:0} for the chat pane");
            }
            // 最大化した小さい画面や、作業領域自体が 640 未満の回は
            // その場で開く。狭い間は自動で畳み直さない（Core 側の規則）
            _callLayout.OpenManually(w);
            AnimateCallPlan(_callLayout.Current(w));
        }
        _app.RelayoutCall();
        RefreshBar();
    }

    /// <summary>
    /// 右の通話専用の枠を作る。同じ環境（UserDataFolder）を共有するので
    /// ログインは引き継がれる。中身の手配（許可、覆い、待機）は
    /// 機能側（CallPage）が受け取ってから行う。面は主とコピーの2枚で、
    /// 作り方は同じ。コピーは出番まで隠しておく。
    /// </summary>
    async Task<CoreWebView2?> IWindowPort.CreateCallPageAsync(bool mirror)
    {
        if (_webEnv is null) return null;
        var view = mirror ? _callWebMirror : _callWebPrimary;
        if (view is null)
        {
            view = new WebView2();
            if (mirror) _callWebMirror = view; else _callWebPrimary = view;
            _callHost.Children.Add(view);
            // どちらの面も Visibility は Visible のままにする。畳む
            // （Collapsed）と中のページが「隠れたページ」になり、通話
            // ボタンが有効に戻るまで実機で約1.4秒掛かった（2026-12-23
            // 実機、コピーの面の初回）。表裏は ZIndex で切り替える。
            // 裏の面は表の面の HWND に隠れるだけで、ページ側からは
            // 見えている扱いが続く（主の待機が幅0でも生きているのと同じ）
            view.Visibility = Visibility.Visible;
            Panel.SetZIndex(view, mirror ? 0 : 1);
            await view.EnsureCoreWebView2Async(_webEnv);
            // 右は半分の幅しか無いが、ページにはデスクトップの幅で
            // 見せる。狭い幅のまま通話カードを作ると、公式側が小さい
            // 画面用の姿（白いカード）で出てくる。通話スクリプトの
            // 寸法はズーム込みで計算しているので、見える大きさは同じだ
            view.ZoomFactor = 0.5;
            view.DefaultBackgroundColor = System.Drawing.Color.FromArgb(11, 13, 18);
            // 寸法は変えず、隠れている間も描画を通常のまま保つ
            try { view.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; }
            catch { /* この版に口が無い回は何もしない */ }
            _callWeb ??= _callWebPrimary;
        }
        _layoutTimer?.Stop(); _layoutDone = null;   // 掴んでいる間は即時が正解
        foreach (var g in _resizeGrips) g.BringToFront();
        return view.CoreWebView2;
    }

    /// <summary>
    /// 右に出す面の切り替え。通話の開始でコピーを表へ、終わりで主へ
    /// 戻す。面の割り振り（列の幅）は変えない。切り替えは ZIndex の
    /// 入れ替えだけで、どちらの面も Visible のままにする。畳むと中の
    /// ページが隠れた扱いになり、通話ボタンの有効化が遅れる（上の
    /// CreateCallPageAsync の注記）。寝かせない約束は両面とも同じ。
    /// </summary>
    void IWindowPort.SetCallPaneActive(bool mirror)
    {
        var active = mirror ? _callWebMirror : _callWebPrimary;
        if (active is null) return;
        _callWeb = active;
        if (_callWebPrimary is not null)
            Panel.SetZIndex(_callWebPrimary, mirror ? 0 : 1);
        if (_callWebMirror is not null)
            Panel.SetZIndex(_callWebMirror, mirror ? 1 : 0);
    }

    // ── 下部の並び ─────────────────────────────────────────────────────────
    // バーは常に窓の全幅で、位置は BarLayout が幅だけで決める。
    // ここはその数字を置いて、パネルの出入りと塗りだけを揃える。
    // 通話かどうかも、停止が出ているかも、位置の入力に入らない。
    // だからホームでも通話中でも、畳んでも開いても、オーブは窓の
    // 真ん中に居続けて、歯車とパネルは左右の端で対になる。
    // バーの面の左端。線もボタンの並びも即座に切り替える。以前は
    // ボタンの並びだけ短く滑らせていたが、閉じる回に「一覧が閉じる
    // →帯の色が変わる→ボタンが動く」の段になって見えた
    // （2026-12-24 作者）。同時に起きる方が正しい
    double _railXShown, _railXTarget;
    void SetRailX(double x)
    {
        _railXTarget = x;
        _railXShown = x;
        LayoutBar();
    }

    void LayoutBar()
    {
        if (_bar is null || _orbButton is null
            || _panelButton is null) return;
        var w = _bar.ActualWidth;
        if (w <= 0) return;
        var cy = VoiceStrip.CenterY;
        void Place(Border b, double x)
        {
            b.HorizontalAlignment = HorizontalAlignment.Left;
            b.VerticalAlignment = VerticalAlignment.Top;
            b.Margin = new Thickness(x, cy - b.Height / 2, 0, 0);
        }

        var plan = BarLayout.Compute(w, _railXShown);
        _voiceStrip.SetLayout(plan.OrbCenterX);
        // 緊急停止は左の区画。ジョブ中だけ出ても中央は動かない
        Place(_stopButton, plan.StopX);
        Place(_dictationButton, plan.DictationX);
        Place(_orbButton, plan.OrbX);
        Place(_callTile, plan.CallX);
        Place(_panelButton, plan.PanelX);
        // 各ボタンの発光の上限は、中心からバーの一番近い端までの距離。
        // 上35・下38が中央の3つでは先に当たり、両端の道具は左右も見る
        double Room(double cx) => Math.Min(Math.Min(cx, w - cx),
            Math.Min(cy, _bar.ActualHeight - cy));
        _dictationButton.GlowRoom = Room(plan.OrbCenterX - BarLayout.CallOffset);
        _callTile.GlowRoom = Room(plan.OrbCenterX + BarLayout.CallOffset);
        _stopButton.GlowRoom = Room(plan.StopX + BarLayout.StopSize / 2);
        _panelButton.GlowRoom = Room(plan.PanelX + BarLayout.SideHit / 2);

        // パネルは通話が立っている間だけ。開始中に出すと、接続の途中で
        // 畳めて右の幅が変わってしまう。場所は空いたままなので、
        // 出た瞬間に何も跳ねない
        _panelButton.Visibility = _app.Voice.CallActive ? Visibility.Visible : Visibility.Collapsed;
        _panelIcon.SetPanelOpen(_callLayout.ChatOpen);
        // 球も一緒に持ち上げる。左の部屋の塗りだけだと小さいので、
        // 開いている回は菫が少し入って、畳んだ回は歯車と同じ待機の姿
        _panelButton.SetFace(_callLayout.ChatOpen
            ? BarPalette.PanelOpen
            : BarPalette.Tool);
    }
}
