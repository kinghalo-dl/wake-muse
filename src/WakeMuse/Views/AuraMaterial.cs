using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WakeMuse.Core;

namespace WakeMuse.Views;

/// <summary>
/// 下部バーの丸いもの全部の質感（2026-12-22 作者の指摘）。
/// 中央のオーブだけが光沢のある球で、他のボタンは平らな塗りに
/// アイコンを置いただけだったので、同じバーに違う言語が2つあった。
///
/// 質感の正本はオーブだ。中心を左上（0.34, 0.30）へ寄せた放射勾配の
/// 球、状態の色の発光、待機中でも輪郭が見える
/// 1pxの縁。この1枚を <see cref="AuraMaterial.Draw"/>
/// に集めて、オーブ（VoiceStrip）も音声入力も通話も歯車もパネルも
/// 緊急停止も同じ部品で描く。ボタンごとに似た絵を描き直すとまたずれる。
///
/// 強さは <see cref="AuraFace.Energy"/> の1本で割る。0 が待機中の
/// オーブ（炭色に状態の色が少し混ざるだけ）、1 が声のあるオーブ
/// （白い頭から状態の色を経て暗い裾へ落ちる）。主役はオーブなので、
/// 音声入力と通話は色の付いた顔でも 0.6〜0.8 に留め、歯車とパネルは
/// ほぼ待機の姿で、開いているパネルだけ少し持ち上げる。大きさの差
/// （オーブ半径30、中央の2つ24、両端19、停止17）もそのまま効く。
/// </summary>
internal readonly record struct AuraFace(Color Color, double Energy, double Glow)
{
    public static AuraFace Lerp(AuraFace a, AuraFace b, double t) => new(
        Theme.Mix(a.Color, b.Color, t),
        a.Energy + (b.Energy - a.Energy) * t,
        a.Glow + (b.Glow - a.Glow) * t);
}

internal static class AuraMaterial
{
    /// <summary>
    /// 球を1枚描く。hover と press は 0〜1 で、ホバーは発光を
    /// 少し持ち上げ、押下は沈める。大きさの伸縮は呼び側の
    /// RenderTransform が持つ（アイコンごと動かないと絵だけが滑る）。
    /// </summary>
    public static void Draw(DrawingContext dc, double cx, double cy, double r,
        AuraFace face, double hover = 0, double press = 0, double underlay = 3,
        bool ownGlow = true, double glowRoom = double.MaxValue)
    {
        var col = face.Color;
        var e = Math.Clamp(face.Energy + 0.14 * hover - 0.10 * press, 0, 1);
        var glow = Math.Clamp(face.Glow + 0.30 * hover - 0.15 * press, 0, 1.2);
        // オーブだけはここで光らせない。オーブの光は後ろへ
        // 広がる後光（DrawOrbHalo）で、球より先に描くものだからだ
        if (ownGlow && glow > 0.01)
        {
            // 外へ滲む光は最小限（2026-12-22 作者）。外へ広げると
            // どうしても領域の区切りが見えるので、球の縁が背景に
            // 馴染む数pxだけに留め、声の大小は中（芯と明るさ）で出す。
            // 端までの距離の上限は念のため残す
            var glowR = Math.Min(r + 4 + 3 * glow, Math.Max(r, glowRoom));
            dc.DrawEllipse(
                Falloff(col, 130 * glow, (0, 1), (0.65, 0.70), (0.82, 0.34), (0.93, 0.11), (1, 0)),
                null, new Point(cx, cy), glowR, glowR);
        }
        // 球より大きい暗い下地は置かない。元は波形を切るつもりで入れたが、
        // アクティブで発光すると黒い縁だけが浮いて見えた（2026-12-22 作者）
        _ = underlay;

        var sphere = new RadialGradientBrush
        {
            Center = new Point(0.34, 0.30),
            GradientOrigin = new Point(0.34, 0.30),
            RadiusX = 0.78, RadiusY = 0.78,
        };
        // 光沢は全状態で待機の水準に揃える（2026-12-22 作者「通話中や
        // アクティブ時の過剰な光沢が消せてない。全ての状態の光沢を
        // 今のものに揃えないと」）。左上の艶を外した後も、球の頭の
        // 白さは Energy に比例して伸びていたので、アクティブな状態
        // （Energy 0.68〜1.0）ほど頭が白く光って見えた。白への混ぜは
        // 待機中の主ボタンの Energy（0.52）で頭打ちにし、それより
        // 上の Energy は色の濃さ（裾の段）と芯の大きさ・明るさ、
        // 大きさの膨らみだけで効かせる。状態の色相と段差は不変
        var ge = Math.Min(e, 0.52);
        // 待機の姿と声のある姿の間を Energy で渡る。両端はオーブの
        // 元の数字そのもので、中間のボタンも同じ直線上に乗る
        sphere.GradientStops.Add(new GradientStop(Theme.Mix(
            Theme.Mix(Theme.CPanel2, col, 0.33),
            Theme.Mix(col, Colors.White, 0.78), ge), 0));
        // 中の色の立ち方も Energy で動かす。声が大きいほど明るい
        // 領域が縁の方まで広がるので、外へ滲ませなくても大小が読める
        sphere.GradientStops.Add(new GradientStop(Theme.Mix(
            Theme.Mix(Theme.CPanel2, col, 0.18),
            Theme.Mix(col, Colors.White, 0.10), ge), 0.36 + 0.36 * e));
        sphere.GradientStops.Add(new GradientStop(Theme.Mix(
            Theme.Mix(Theme.CPanel2, col, 0.08),
            Theme.Mix(col, Theme.CBg, 0.45), e), 1));
        // 待機中でも輪郭が見える。押せるものだと分かる手がかりはここだけだ
        dc.DrawEllipse(sphere,
            new Pen(Theme.Frozen(Theme.WithAlpha(col,
                (byte)Math.Clamp(150 + 70 * hover, 0, 230))), 1),
            new Point(cx, cy), r, r);

        // 球の中の芯。声や状態の強さ（Glow）で芯の大きさと明るさが
        // 変わる。ここが主役で、外の滲みは縁を馴染ませるだけだ
        var k = Math.Clamp(glow, 0, 1.2);
        if (k > 0.02)
        {
            dc.PushClip(new EllipseGeometry(new Point(cx, cy), r, r));
            // 芯の白さも光沢なので、待機の水準（Glow 0.3 相当）で
            // 頭打ちにする。芯の大きさと濃さは Glow のまま効かせる
            // （声への反応はそちらが持つ。2026-12-22 作者の光沢統一）
            var core = Theme.Mix(col, Colors.White,
                0.10 + 0.30 * Math.Min(0.30, k));
            var coreR = r * (0.38 + 0.62 * Math.Min(1, k));
            dc.DrawEllipse(
                Falloff(core, 25 + 155 * k, (0, 1), (0.35, 0.82), (0.65, 0.45), (0.85, 0.16), (1, 0)),
                null, new Point(cx - r * 0.10, cy - r * 0.12), coreR, coreR * 0.94);
            dc.Pop();
        }

        // 左上の艶（白いハイライト）は置かない（2026-12-22 作者）。
        // フラット化の作り直しはやめ、今の形のまま光沢だけを消す、
        // という決め。残っていた光沢は球の頭の白さと芯の白さで、
        // どちらも上の頭打ちで全状態を待機の水準に揃えた。
        // 沈みは大きさと Energy/Glow の増減で読める
    }

    /// <summary>
    /// オーブの縁の馴染み。窓の光源はオーブ1つだけで、光るのは
    /// 球の中だ（2026-12-22 作者）。外へ広げる光は、半径を端で
    /// 抑えても帯の形を出して領域の区切りを見せるので、横の
    /// 溜まりごと外した。残るのは縁の数pxだけで、声の大小は
    /// Draw の芯の大きさ・明るさ・勾配の立ち方が持つ。
    /// </summary>
    public static void DrawOrbHalo(DrawingContext dc, double cx, double cy, double r,
        AuraFace face, double hover, double press, double roomAbove, double flash,
        double width, double strength = 1)
    {
        // 縦の上限は決め打ちでなく、オーブ中心からバー上端までの
        // roomAbove そのもの。声が最大でも半径はここで頭打ちになり、
        // 勾配は上端で0になるので、入力欄へ光が被ることはない
        // （描画自体もバーの矩形で切ってある）。strength は明るい
        // 背景で光が沈む分だけ濃さを上げる。色相は変えない
        flash = Math.Clamp(flash, 0, 1);
        // ホバーと押下は球の発光より弱く効かせる。球の +0.30 をそのまま
        // 渡すと、触れるたびに溜まりが60pxほど広がって大げさになる
        var g = Math.Clamp(face.Glow + 0.12 * hover - 0.06 * press + 0.50 * flash,
            0, 1.25);
        var col = flash > 0
            ? Theme.Mix(face.Color, BarPalette.ColorOf("OrbOwn"), flash * 0.75) : face.Color;

        // 外へは広げない（2026-12-22 作者）。横に溜まる光は帯の形を
        // 出して領域の区切りを見せるので、残すのは球の縁が背景に
        // 馴染む数pxだけ。声の大小は球の中の芯と明るさ（Draw）が持つ
        _ = width;
        var haloR = Math.Min(r + 4 + 4 * g, Math.Max(r, roomAbove));
        dc.DrawEllipse(
            Falloff(col, (20 + 130 * g) * strength,
                (0, 1), (0.68, 0.68), (0.84, 0.32), (0.94, 0.10), (1, 0)),
            null, new Point(cx, cy), haloR, haloR);
    }

    /// <summary>中心の濃さと、半径に対する落ち方で作る放射勾配。
    /// 段が少ないと暗い炭色の上で輪の境目が見えるので、6段で渡す。</summary>
    static RadialGradientBrush Falloff(Color c, double peakAlpha,
        params (double At, double Of)[] stops)
    {
        var b = new RadialGradientBrush();
        foreach (var (at, of) in stops)
            b.GradientStops.Add(new GradientStop(
                Theme.WithAlpha(c, (byte)Math.Clamp(peakAlpha * of, 0, 255)), at));
        return b;
    }
}

/// <summary>
/// バーの丸ボタン。球と、その上のアイコンと、動きを持つ。
///
/// 動きは全部この中にある。状態が変われば色と質感が 260ms で渡り、
/// ホバーで少し持ち上がって押すと沈む。呼吸するのは録音中や
/// 開始中のように実際に何かが起きている間だけで、待機中は
/// タイマー自体が止まる。常駐アプリの待機中CPU（全体の0.48%、
/// 2026-12-20 実測）を、見た目のために悪くしない。
///
/// 前の作りはホバーで Opacity を 0.85 に落とすだけだった。光るものが
/// 触れられて暗くなるのは逆で、しかもアイコンまで一緒に薄くなった。
/// </summary>
internal sealed class AuraButton : Border
{
    sealed class Disc(AuraButton owner) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc) => owner.RenderDisc(dc);
    }

    readonly Disc? _disc;
    readonly Grid _root = new();
    readonly ScaleTransform _scale = new();
    readonly double _radius;
    DispatcherTimer? _timer;
    AuraFace _from, _target;
    bool _hasFace, _pulse, _inside, _down;
    long _transitionAt, _pulseAt, _lastTick;
    double _transitionMs = AuraMotion.TransitionMs;
    double _hover, _press;

    /// <summary>押せない顔の間は false。ホバーでも持ち上がらない。</summary>
    public bool InteractionEnabled { get; set; } = true;
    /// <summary>球を自分で描かないボタン（オーブ）用。ホバーと押下を渡す。</summary>
    public Action<double, double>? InteractionChanged { get; set; }
    /// <summary>中心からバーの一番近い端までの距離。発光の半径の上限で、
    /// 配置の側が骨格から測って渡す。半径が端を超えると、WebView の
    /// 裏へ回り込んだ分が真っ直ぐ途切れて見える（2026-12-22 作者）。</summary>
    public double GlowRoom { get; set; } = double.MaxValue;

    public AuraButton(double size, double discRadius, UIElement? content = null,
        bool ownDisc = true)
    {
        Width = Height = size;
        _radius = discRadius;
        CornerRadius = new CornerRadius(size / 2);
        // 面は Disc が描く。ここは当たり判定だけなので透明でよいが、
        // null だと空白部分が当たらなくなる
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _scale;
        if (ownDisc)
        {
            _disc = new Disc(this) { Margin = new Thickness(-48) };
            _root.Children.Add(_disc);
        }
        if (content is not null) _root.Children.Add(content);
        Child = _root;

        MouseEnter += (_, _) => { _inside = true; Wake(); };
        MouseLeave += (_, _) => { _inside = false; Wake(); };
        MouseLeftButtonDown += (_, _) => { _down = true; Wake(); };
        MouseLeftButtonUp += (_, _) => { _down = false; Wake(); };
        // 音声入力は長押しのためにマウスを掴むので、掴んだまま外へ
        // 滑り出したら沈みを戻す。取り消しになる操作が押した顔の
        // ままなのは嘘だ
        MouseMove += (_, e) =>
        {
            if (!IsMouseCaptured) return;
            var at = e.GetPosition(this);
            var inside = at.X >= -6 && at.Y >= -6
                && at.X <= Width + 6 && at.Y <= Height + 6;
            if (inside != _inside) { _inside = inside; Wake(); }
        };
        LostMouseCapture += (_, _) => { _down = false; Wake(); };
    }

    /// <summary>球の上へ中身を置く。組み立ての順番が後になるボタン用。</summary>
    public void AddContent(UIElement content) => _root.Children.Add(content);

    public void SetFace(AuraFace face, bool pulse = false, double? transitionMs = null)
    {
        if (transitionMs is { } tm) _transitionMs = tm;
        var now = Environment.TickCount64;
        if (!_hasFace)
        {
            _hasFace = true;
            _from = _target = face;
            _transitionAt = now - (long)_transitionMs;
        }
        else if (face != _target)
        {
            // 途中で状態が変わったら、今見えている姿から渡り直す
            _from = CurrentFace(now);
            _target = face;
            _transitionAt = now;
        }
        if (pulse && !_pulse) _pulseAt = now;
        _pulse = pulse;
        Wake();
    }

    AuraFace CurrentFace(long now)
    {
        var t = (now - _transitionAt) / _transitionMs;
        return t >= 1 ? _target : AuraFace.Lerp(_from, _target, AuraMotion.EaseOutCubic(t));
    }

    void RenderDisc(DrawingContext dc)
    {
        if (!_hasFace) return;
        var now = Environment.TickCount64;
        var face = CurrentFace(now);
        var r = _radius;
        if (_pulse)
        {
            var p = AuraMotion.Pulse(now - _pulseAt);
            face = face with
            {
                Energy = Math.Clamp(face.Energy + 0.10 * p, 0, 1),
                Glow = face.Glow + 0.35 * p,
            };
            r += 1.1 * p;
        }
        AuraMaterial.Draw(dc, Width / 2 + 48, Height / 2 + 48, r, face, _hover, _press,
            glowRoom: GlowRoom);
    }

    void Wake()
    {
        _lastTick = Environment.TickCount64;
        _timer ??= MakeTimer();
        if (!_timer.IsEnabled) _timer.Start();
        Step(0);
    }

    DispatcherTimer MakeTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        t.Tick += (_, _) =>
        {
            var now = Environment.TickCount64;
            var dt = now - _lastTick;
            _lastTick = now;
            if (Step(dt)) t.Stop();   // 収まったらタイマー自体を止める
        };
        return t;
    }

    /// <summary>1歩進める。もう何も動いていなければ true。</summary>
    bool Step(double dt)
    {
        var on = InteractionEnabled;
        _hover = AuraMotion.Approach(_hover, on && _inside ? 1 : 0, dt, 70);
        _press = AuraMotion.Approach(_press, on && _down && _inside ? 1 : 0, dt, 45);
        var s = 1 + 0.035 * _hover - 0.075 * _press;
        _scale.ScaleX = _scale.ScaleY = s;
        _disc?.InvalidateVisual();
        InteractionChanged?.Invoke(_hover, _press);
        var now = Environment.TickCount64;
        return !_pulse
            && now - _transitionAt >= _transitionMs
            && _hover is 0 or 1 && _press is 0 or 1;
    }
}
