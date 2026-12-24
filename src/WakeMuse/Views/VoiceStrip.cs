using System.Windows;
using System.Windows.Media;
using WakeMuse.Core;

namespace WakeMuse.Views;

/// <summary>
/// 下部の声の面（A2「オーブ中心」）。中央にオーブを置く。オーブ自体が
/// ミュートボタンで、押す口とマイクの印は MainWindow がこの面の上へ
/// 重ねる。ここは描画だけを握る。
///
/// 音に反応する点の波形は 2026-12-22 に作者が外した。声への反応は
/// オーブの芯（明るさと膨らみと後光）だけが持つ。オーブは菫
/// （2026-12-22 に通話ボタンと色を入れ替え）、考え中は琥珀と
/// オーブの周りの12点、ミュートは暗い赤。
///
/// 窓の光源はこのオーブ1つだけだ。背景と窓の縁はもう光らないので、
/// 声の水準で広がる光は全部、オーブの後光が持つ。
///
/// 描き直しは呼び側のタイマーが握る。待機とミュートではタイマー
/// 自体が止まっているので、常駐していてもここは CPU を食わない。
/// 通話中だけは、公式側でミュートしていても相手の声を拾うために
/// タイマーが回り続ける。
/// </summary>
internal sealed class VoiceStrip : FrameworkElement
{
    /// <summary>オーブの中心の上からの距離。ボタンと左右の丸もここへ揃える。</summary>
    // WebView の下端からオーブまでの隙間は、枠の下余白3＋ここの5で8
    // （2026-12-22 作者「隙間、20%くらいまで詰めて」。前は14＋24=38）。
    // 中心から窓の下端までの38は変えていないので、詰めた分は全部
    // WebView へ返る。ボタンも歯車もこの中心へ揃う
    public const double CenterY = 35;
    public const double OrbRadius = 30;
    bool _micOff;
    // オーブの中心。並びは BarLayout が窓幅だけで決め、MainWindow が渡す。
    // 未指定なら従来どおり中央
    double _orbCenterX = double.NaN;
    // オーブのボタンのホバーと押下。球はこちらが描くので、動きの
    // 数字だけを AuraButton から受け取る。タイマーは向こうが持ち、
    // 収まれば止まるので、待機中にここが回り続けることはない
    double _hover, _press;

    public void SetInteraction(double hover, double press)
    {
        if (_hover == hover && _press == press) return;
        _hover = hover; _press = press;
        InvalidateVisual();
    }

    public void SetLayout(double orbCenterX)
    {
        if (_orbCenterX == orbCenterX) return;
        _orbCenterX = orbCenterX;
        InvalidateVisual();
    }

    /// <summary>ページの背景が明るいか。バーもその色になるので、
    /// 光は色相を変えずに濃さだけ上げる。</summary>
    public bool LightBackground { get; set; }
    /// <summary>ページの左の帯の縦の区切り線（位置・太さ・色）。読めなかった
    /// 回は null で描かない。ずれた線は無い線より目立つためだ。</summary>
    public (double X, double Width, Color Color)? RailLine { get; set; }
    /// <summary>サイドチャット一覧の区切り線。広い窓でだけ出る。</summary>
    public (double X, double Width, Color Color)? ListLine { get; set; }
    /// <summary>一覧の地の色。一覧が開いている回だけ、帯の左側を
    /// この色で塗ってパネルが帯まで続いて見えるようにする。
    /// 切り替えの回だけ描き直すので、常時の負担にはならない。</summary>
    public Color? PanelColor { get; set; }
    /// <summary>列（レール）の地の色。本文の地とは別色なので、帯の
    /// 左端はこれに合わせる。読めなかった回は null で塗らない。</summary>
    public Color? RailBg { get; set; }
    public VoiceVisualState State { get; private set; } = VoiceVisualState.Idle;
    public double Level { get; set; }
    /// <summary>考え中の12点の回り具合。タイマーが進める。</summary>
    public double Phase { get; set; }
    /// <summary>合言葉を拾った瞬間の瞬き（1→0、600ms）。光源をオーブ
    /// 1つに絞ったので、窓の縁でなくオーブの後光が瞬く。タイマーは
    /// 呼び側が瞬きの間だけ回し、終われば止まる。変わった回だけ
    /// 描き直すので、瞬きの頭が最初のタイマーまで遅れない。</summary>
    public double Flash
    {
        get => _flash;
        set { if (_flash != value) { _flash = value; InvalidateVisual(); } }
    }
    double _flash;

    /// <summary>
    /// 自分のマイクが切れているか。状態とは分けて持つ。通話中に公式側で
    /// ミュートしていても相手は喋るので、色は発話中のまま、
    /// オーブにだけ斜線が残る形が要るためだ。
    /// </summary>
    public bool MicOff
    {
        get => _micOff;
        set { if (_micOff != value) { _micOff = value; InvalidateVisual(); } }
    }

    public VoiceStrip() => Height = 73;

    public void SetState(VoiceVisualState state)
    {
        if (State == state) return;
        State = state;
        if (state is VoiceVisualState.Muted or VoiceVisualState.Idle)
            Level = 0;
        InvalidateVisual();
    }

    /// <summary>今の水準をオーブの芯へ渡して描き直す。40ms ごとに呼ばれる。</summary>
    public void SetLevel(double level)
    {
        Level = level;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        // 初回の案内では高さが違う。中心は面の中に収まる所へ置く
        var cy = Math.Min(CenterY, h / 2 + 8);
        var cx = double.IsFinite(_orbCenterX) ? Math.Clamp(_orbCenterX, 0, w) : w / 2;
        // 待機も菫をうっすら持つ（2026-12-22 作者）。灰のままだと
        // 聞いているのか止まっているのかが分からない。ミュート中だけが
        // 暗い赤に沈む
        // 色は BarPalette（使い手の設定が効く置き場）から取る
        var col = State switch
        {
            VoiceVisualState.Idle => BarPalette.ColorOf("OrbIdle"),
            VoiceVisualState.Listening => BarPalette.ColorOf("OrbOwn"),
            VoiceVisualState.Speaking => BarPalette.ColorOf("OrbOther"),
            VoiceVisualState.Thinking => BarPalette.ColorOf("OrbThinking"),
            VoiceVisualState.InCall => BarPalette.ColorOf("OrbInCall"),
            VoiceVisualState.Muted => BarPalette.ColorOf("OrbMuted"),
            _ => BarPalette.ColorOf("OrbIdle"),
        };
        var active = State is VoiceVisualState.Listening or VoiceVisualState.Speaking;
        var level = active ? Math.Clamp(Level, 0, 1) : 0;

        // オーブの大きさと顔は先に決める。後光を球より先に描くためだ
        var r = State switch
        {
            VoiceVisualState.Listening or VoiceVisualState.Speaking => OrbRadius + 1.2 * level,
            _ => OrbRadius,
        };
        // ミュート中は待機よりさらに沈める。絵が無い分、暗さと赤い
        // 「聞いていない」が色相で読めるようにする。
        // 待機の青緑は静的な絵で、タイマーは止まったまま。音が入ると
        // 聞き取りに移って、明るさも発光も膨らみも実際の水準そのもの
        // から取る。演出の呼吸は入れない。水準が
        // しきい値を下回れば待機の絵に戻ってタイマーが自分で止まる
        var face = State switch
        {
            VoiceVisualState.Muted => BarPalette.OrbMuted,
            VoiceVisualState.Idle => BarPalette.OrbIdle,
            VoiceVisualState.Listening or VoiceVisualState.Speaking =>
                BarPalette.OrbVoiced(State == VoiceVisualState.Listening, level),
            VoiceVisualState.InCall => BarPalette.OrbInCall,
            _ => BarPalette.OrbThinking,
        };

        // 帯の左側の地。列の地と一覧の地は本文の地と別色なので、
        // ページ側の実測色で塗り分けて、帯がページの続きに見える
        // ようにする。後光より先に塗る（光は地の上にも薄く乗る）
        var railLeft = RailLine is { } rl0 ? Math.Max(0, rl0.X - rl0.Width) : 0;
        if (RailBg is { } rbg && RailLine is not null)
            dc.DrawRectangle(new SolidColorBrush(rbg), null,
                new Rect(0, 0, railLeft, h));
        if (ListLine is { } pl)
        {
            var fill = PanelColor ?? RailBg;
            if (fill is { } pc)
                dc.DrawRectangle(new SolidColorBrush(pc), null,
                    new Rect(railLeft, 0, Math.Max(0, pl.X - railLeft), h));
        }

        // ── 後光 ── 窓の光源はオーブ1つだけ（2026-12-22 作者。
        // 右上の背景も光らせていた頃は光源が2つあるように見えた）。
        // 声の水準で広がる分はここで、バーの面の中に収める。切り取りを
        // 明示するのは、初回の案内のように面の下に文字がある回でも
        // 光が面の外へ漏れないようにするためだ
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
        AuraMaterial.DrawOrbHalo(dc, cx, cy, r, face, _hover, _press,
            roomAbove: Math.Min(cy, h - cy), Flash, w, LightBackground ? 1.9 : 1);
        dc.Pop();

        // ページの縦の区切り線の続き。帯があるので線はここで切れる。
        // ページ側の実測（位置・太さ・色）どおりに帯の中へ続ける。
        // 実測の X は線の右端なので、描くのは [X-太さ, X] の範囲
        // （2026-12-24 実機。X から描くと太さの分だけ右へずれていた）
        if (RailLine is { } rail)
            dc.DrawRectangle(new SolidColorBrush(rail.Color), null,
                new Rect(Math.Max(0, rail.X - rail.Width), 0, Math.Max(1, rail.Width), h));
        if (ListLine is { } list)
            dc.DrawRectangle(new SolidColorBrush(list.Color), null,
                new Rect(Math.Max(0, list.X - list.Width), 0, Math.Max(1, list.Width), h));

        // ── オーブ ── 質感の正本はここだったが、描く部品自体は
        // AuraMaterial へ集めて、バーの丸いもの全部で共用する。
        // オーブが主役なのは、声のあるときに Energy が1まで行くのと、
        // 一番大きくて水準で膨らむことによる。発光は上の後光が持つので、
        // 球の部品の発光は切る（二重に光らせると縁だけが浮く）
        AuraMaterial.Draw(dc, cx, cy, r, face, _hover, _press, underlay: 4,
            ownGlow: false);
        if (State == VoiceVisualState.Thinking)
        {
            // 周りの12点。明るい頭が回る。待ちの区間だけ出る
            for (var i = 0; i < 12; i++)
            {
                var a = Math.PI * 2 * i / 12;
                var t = ((i / 12.0 - Phase) % 1 + 1) % 1;
                var alpha = (byte)(36 + 200 * Math.Pow(1 - t, 2.2));
                dc.DrawEllipse(Theme.Frozen(Theme.WithAlpha(col, alpha)), null,
                    new Point(cx + Math.Cos(a) * (r + 4), cy + Math.Sin(a) * (r + 4)),
                    2.0, 2.0);
            }
        }
        // ミュートは斜線でなく色で言う（2026-12-22 作者。赤は要るが
        // 斜め線はいらない）。球自体が暗い赤に沈み、縁も赤くなる。
        // 通話中に相手が喋っている間は球が菫のままなので、縁の赤が
        // ミュートの合図として残る
        if (_micOff)
            dc.DrawEllipse(null,
                new Pen(Theme.Frozen(Theme.WithAlpha(BarPalette.ColorOf("OrbMuted"), 190)), 1.6),
                new Point(cx, cy), r, r);
    }
}
