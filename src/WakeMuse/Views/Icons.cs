using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using WakeMuse.Core;

namespace WakeMuse.Views;

/// <summary>
/// 線のアイコン。ほとんどはモック（mocks/20261220/draw.py の
/// icon()）の幾何をそのまま WPF の形へ移した自前のもので、
/// panel-left と phone は Lucide（ISC）の幾何そのままだ
/// （THIRD_PARTY_NOTICES.md）。座標は 24×24 で、線の太さは 1.9。
/// </summary>
internal sealed class AuraIcon : Canvas
{
    readonly List<Shape> _strokes = new();
    readonly List<Shape> _fills = new();
    // panel-left の左の部屋（チャット）。開いている回だけ塗って状態を読ませる
    Shape? _panelPane;
    // 受話器の向き。取る形と置く形は同じ絵の回転で、間も動かす
    RotateTransform? _phoneTurn;
    DispatcherTimer? _phoneTimer;
    double _phoneFrom, _phoneTarget;
    long _phoneAt;
    bool _phoneRinging;

    public AuraIcon(string name, double size = 22)
    {
        Width = Height = 24;
        // 24 の物差しで描いて、置く大きさへ丸ごと拡縮する
        if (Math.Abs(size - 24) > 0.01)
        {
            LayoutTransform = new ScaleTransform(size / 24, size / 24);
        }
        IsHitTestVisible = false;
        const double c = 12;
        switch (name)
        {
            case "monitor":
                Add(Rounded(c - 11, c - 8, 22, 15, 3));
                Add(Line(c, c + 7, c, c + 11));
                Add(Line(c - 6, c + 11, c + 6, c + 11));
                break;
            case "monitor-off":
                Add(Rounded(c - 11, c - 8, 22, 15, 3));
                Add(Line(c, c + 7, c, c + 11));
                Add(Line(c - 6, c + 11, c + 6, c + 11));
                Add(Line(c - 10, c + 11, c + 10, c - 11));
                break;
            case "sparkle":
            {
                var pts = new PointCollection();
                for (var i = 0; i < 8; i++)
                {
                    var a = Math.PI * i / 4 - Math.PI / 2;
                    var r = i % 2 == 0 ? 11 : 3.4;
                    pts.Add(new Point(c + Math.Cos(a) * r, c + Math.Sin(a) * r));
                }
                Add(new Polygon { Points = pts, StrokeLineJoin = PenLineJoin.Round });
                break;
            }
            case "reload":
            {
                // Lucide rotate-cw（ISC）の幾何そのまま。円弧の続きと
                // 矢印の角で、回して読み直す形にする
                Add(new Path
                {
                    Data = Geometry.Parse(
                        $"M {c + 9},{c} A 9,9 0 1 1 {c},{c - 9} "
                        + $"C {c + 2.52},{c - 9} {c + 4.93},{c - 8} {c + 6.74},{c - 6.26} "
                        + $"L {c + 9},{c - 4}"),
                });
                Add(new Polyline { Points = new PointCollection
                    { new(c + 9, c - 9), new(c + 9, c - 4), new(c + 4, c - 4) } });
                break;
            }
            case "mic":
                Mic(c);
                break;
            case "mic-off":
                Mic(c);
                Add(Line(c - 10, c + 11, c + 10, c - 11));
                break;
            case "shield":
            {
                var pts = new PointCollection
                {
                    new(c, c - 12), new(c + 10, c - 8), new(c + 10, c + 2),
                    new(c, c + 12), new(c - 10, c + 2), new(c - 10, c - 8),
                };
                Add(new Polygon { Points = pts, StrokeLineJoin = PenLineJoin.Round });
                break;
            }
            case "gear":
            {
                // 上の列の線画と同じ作り。24 の物差しで 2〜22 に収め、
                // 線は全部同じ太さ。歯だけ太くすると太陽に見える
                // （2026-12-22 作者）。歯は外の円に食い込ませて、
                // 輪郭が1つの歯車として読めるようにする
                for (var i = 0; i < 8; i++)
                {
                    var a = Math.PI * i / 4 + Math.PI / 8;
                    Add(Line(c + Math.Cos(a) * 7.6, c + Math.Sin(a) * 7.6,
                             c + Math.Cos(a) * 10, c + Math.Sin(a) * 10));
                }
                Add(Circle(c, c, 7.6));
                Add(Circle(c, c, 3));
                foreach (var sh in _strokes) sh.StrokeThickness = 1.7;
                break;
            }
            case "octagon":
            {
                var pts = new PointCollection();
                for (var i = 0; i < 8; i++)
                {
                    var a = Math.PI * i / 4 + Math.PI / 8;
                    pts.Add(new Point(c + Math.Cos(a) * 11, c + Math.Sin(a) * 11));
                }
                Add(new Polygon { Points = pts, StrokeLineJoin = PenLineJoin.Round });
                var bar = Line(c - 5, c, c + 5, c);
                bar.StrokeThickness = 2.4;
                Add(bar);
                break;
            }
            case "phone":
            {
                // Lucide phone（ISC）の幾何そのまま。モックの受話器は
                // 弧と両側の塊で、実機ではヘッドホンにしか見えなかった
                // （2026-12-22 作者）。斜めの受話器なら一目で電話だし、
                // 135度回すと凸が上で両端が下を向く「置く」形になるので、
                // 通話中かどうかを色だけに頼らずに済む。
                // 線だけだと光る球の上で細いので、中も同じ色で塗る
                _phoneTurn = new RotateTransform(0, c, c);
                var handset = new Path
                {
                    Data = Geometry.Parse(
                        "M 22,16.92 v 3 a 2,2 0 0 1 -2.18,2 "
                        + "a 19.79,19.79 0 0 1 -8.63,-3.07 "
                        + "a 19.5,19.5 0 0 1 -6,-6 "
                        + "a 19.79,19.79 0 0 1 -3.07,-8.67 "
                        + "A 2,2 0 0 1 4.11,2 h 3 a 2,2 0 0 1 2,1.72 "
                        + "a 12.84,12.84 0 0 0 0.7,2.81 "
                        + "a 2,2 0 0 1 -0.45,2.11 L 8.09,9.91 "
                        + "a 16,16 0 0 0 6,6 l 1.27,-1.27 "
                        + "a 2,2 0 0 1 2.11,-0.45 "
                        + "a 12.84,12.84 0 0 0 2.81,0.7 "
                        + "A 2,2 0 0 1 22,16.92 z"),
                    StrokeThickness = 1.4,
                    StrokeLineJoin = PenLineJoin.Round,
                    RenderTransform = _phoneTurn,
                };
                _strokes.Add(handset);
                _fills.Add(handset);
                Children.Add(handset);
                break;
            }
            case "chat":
                Add(Rounded(c - 11, c - 9, 22, 16, 5));
                Add(new Polyline
                {
                    Points = new PointCollection
                        { new(c - 6, c + 7), new(c - 6, c + 12), new(c + 1, c + 7) },
                    StrokeLineJoin = PenLineJoin.Round,
                });
                break;
            case "panel-left":
            {
                // Lucide panel-left（ISC）の幾何そのまま。rect 3,3 18x18
                // rx2 と、左の部屋を切る x=9 の縦線。通話中の並びは左が
                // チャットで右が通話なので、畳む対象は左の部屋だ。
                // 左の部屋は別に持って、開いている回だけ塗る
                _panelPane = new Path
                {
                    Data = Geometry.Parse("M 9,3 L 5,3 A 2,2 0 0 0 3,5 "
                                        + "L 3,19 A 2,2 0 0 0 5,21 L 9,21 Z"),
                    Fill = Brushes.Transparent,
                };
                Children.Add(_panelPane);
                Add(Rounded(3, 3, 18, 18, 2));
                Add(Line(9, 3, 9, 21));
                break;
            }
            case "send":
                // 上向き矢印。送信待ちの顔で、文字は使わない
                Add(Line(c, c + 9, c, c - 9));
                Add(new Polyline
                {
                    Points = new PointCollection
                        { new(c - 7, c - 2), new(c, c - 9), new(c + 7, c - 2) },
                    StrokeLineJoin = PenLineJoin.Round,
                });
                break;
            case "stop-square":
                AddFill(Rounded(c - 6, c - 6, 12, 12, 3));
                break;
            case "spinner":
                Add(new Path
                {
                    Data = Geometry.Parse($"M {c},{c - 10} A 10,10 0 1 1 {c - 9.4},{c - 3.4}"),
                    StrokeThickness = 2.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                });
                break;
            case "expand":
                Add(Line(c - 3, c, c - 11, c));
                Add(new Polyline { Points = new PointCollection
                    { new(c - 7, c - 5), new(c - 12, c), new(c - 7, c + 5) } });
                Add(Line(c + 3, c, c + 11, c));
                Add(new Polyline { Points = new PointCollection
                    { new(c + 7, c - 5), new(c + 12, c), new(c + 7, c + 5) } });
                break;
        }
        SetBrush(Theme.Dim);
    }

    void Mic(double c)
    {
        Add(Rounded(c - 5, c - 11, 10, 15, 5));
        // 筒を抱える弧。モックは 15°〜165° の楕円弧で、ここは下半分を描く
        Add(new Path
        {
            Data = Geometry.Parse($"M {c - 9},{c - 2} A 9,8.5 0 0 0 {c + 9},{c - 2}"),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
        Add(Line(c, c + 8, c, c + 13));
    }

    void Add(Shape s)
    {
        if (s.StrokeThickness == 1) s.StrokeThickness = 1.9;   // 既定のままの形だけ
        s.Fill = Brushes.Transparent;
        s.StrokeStartLineCap = PenLineCap.Round;
        s.StrokeEndLineCap = PenLineCap.Round;
        _strokes.Add(s);
        Children.Add(s);
    }

    void AddFill(Shape s)
    {
        _fills.Add(s);
        Children.Add(s);
    }

    static Rectangle Rounded(double x, double y, double w, double h, double r)
    {
        var e = new Rectangle { Width = w, Height = h, RadiusX = r, RadiusY = r };
        SetLeft(e, x); SetTop(e, y);
        return e;
    }

    static Ellipse Circle(double cx, double cy, double r)
    {
        var e = new Ellipse { Width = r * 2, Height = r * 2 };
        SetLeft(e, cx - r); SetTop(e, cy - r);
        return e;
    }

    static Line Line(double x1, double y1, double x2, double y2) =>
        new() { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 };

    /// <summary>線の太さを丸ごと差し替える。歯車を上の列へ寄せる分で、
    /// ページのアイコンの stroke-width をそのまま使う。</summary>
    public void SetStrokeThickness(double thickness)
    {
        foreach (var s in _strokes) s.StrokeThickness = thickness;
    }

    public void SetBrush(Brush brush)
    {
        foreach (var s in _strokes) s.Stroke = brush;
        foreach (var s in _fills) s.Fill = brush;
    }

    /// <summary>
    /// panel-right の状態。開いていれば右の部屋を塗って線も明るく、
    /// 畳んでいれば輪郭だけを暗く残す。文字も矢印も使わずに、今
    /// どちらの姿かが読める形だ。
    /// </summary>
    /// <summary>
    /// 受話器の姿。待機中は斜めのまま（取る）、通話中は135度回して
    /// 凸が上で両端が下を向く形（置く）。色は赤にもなるが、形だけでも
    /// 今押すと何が起きるかが読める。開始中は取る形のまま小さく
    /// 揺らす。まだ立っていない通話を「置く」形で見せると、押せば
    /// 切れるように見えてしまうためで、呼び出し中の顔が素直だ。
    /// 収まればタイマーは止まる。
    /// </summary>
    public void SetPhonePose(bool inCall, bool ringing)
    {
        if (_phoneTurn is null) return;
        var target = inCall ? 135.0 : 0.0;
        if (ringing == _phoneRinging && target == _phoneTarget) return;
        _phoneFrom = _phoneTurn.Angle;
        _phoneTarget = target;
        _phoneRinging = ringing;
        _phoneAt = Environment.TickCount64;
        _phoneTimer ??= MakePhoneTimer();
        if (!_phoneTimer.IsEnabled) _phoneTimer.Start();
    }

    DispatcherTimer MakePhoneTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        t.Tick += (_, _) =>
        {
            var elapsed = Environment.TickCount64 - _phoneAt;
            var p = elapsed / AuraMotion.PhoneMs;
            var angle = _phoneFrom + (_phoneTarget - _phoneFrom)
                * AuraMotion.EaseOutBack(p);
            if (_phoneRinging) angle += AuraMotion.RingDegrees(elapsed);
            _phoneTurn!.Angle = angle;
            if (!_phoneRinging && p >= 1)
            {
                _phoneTurn.Angle = _phoneTarget;
                t.Stop();
            }
        };
        return t;
    }

    public void SetPanelOpen(bool open)
    {
        if (_panelPane is null) return;
        _panelPane.Fill = open
            ? Theme.Frozen(Theme.WithAlpha(Theme.CAccent, 150))
            : Brushes.Transparent;
        SetBrush(open ? Theme.Text : Theme.Faint);
    }
}
