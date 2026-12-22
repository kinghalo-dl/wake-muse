namespace WakeMuse.Core;

/// <summary>
/// 下部の並び（2026-12-20 作り直し）。前の形は出ている要素を流れで
/// 並べて全体を中央へ寄せていたので、チャットを畳むピルが入ると
/// オーブが中央からずれ、ジョブ中の停止が出てもまたずれた。しかも
/// 通話中はバー自体が左の列だけに収まっていたため、通話の開始と
/// 終了で全部が跳ねていた。
///
/// ここは3つの区画で止める。バーは常に窓の全幅で、左端に歯車、
/// 右端にパネル（通話中だけ）、中央にオーブと通話ボタン。位置は
/// 窓幅だけで決まり、要素の出し入れは入力に入らない。だから
/// パネルが出ても停止が出ても、中央は1pxも動かない。
///
/// 中央は塊ごと中央寄せにはしない。オーブ自体を面の真ん中に固定し、
/// 左脇に音声入力、右脇に通話ボタンを対称に置く（2026-12-22 作者決定）。
/// 塊で寄せるとオーブが真ん中から
/// 36pxほど左へ寄り、窓の中央とも食い違う。
/// オーブが声の面の中心そのものなので、ここだけは真ん中を守る。
///
/// 面の左端は窓の左端とは限らない。サイドバーの縦線をバーへ連続させた
/// ことで、バーは左の列と右の広い面に分かれて見えるようになった。
/// 窓全体の真ん中に置くと、右の面の中では左へ寄って見える
/// （2026-12-22 作者）。線がある回は線から右端までの面の真ん中、
/// 無い回は窓全体の真ん中。通話中も同じ規則で、左のチャットの中の
/// 線から窓の右端までが1つの面になる。通話の面だけ、チャットの面
/// だけに寄せると、開始と終了で中央が大きく跳ぶためだ。
///
/// 歯車とパネルは同じ大きさの小さいアイコンで、当たり判定も同じ
/// 44。左右の重さが合うのはこの対のおかげだ。停止は左の区画で
/// 歯車の脇に出る。音に反応する点の波形は 2026-12-22 に作者が
/// 外した。声への反応はオーブの芯だけが持つ。
/// </summary>
public static class BarLayout
{
    /// <summary>歯車とパネルの当たり判定。見た目のアイコンより大きく取る。</summary>
    public const double SideHit = 44;
    public const double SideInset = 22;
    public const double OrbHit = 68;
    public const double CallSize = 48;
    public const double StopSize = 34;
    /// <summary>オーブ中心から左右のボタン中心まで。オーブ半径30＋隙間20＋半径24。
    /// 音声入力と通話は同じ距離・同じ大きさで、オーブを挟んで対になる。</summary>
    public const double CallOffset = 74;

    /// <summary>
    /// 歯車のホバーの円の半径。基準は muse.ai のサイドバーのアイコンで、
    /// あちらはボタンにマウスを置くと円が光る。歯車の大きさ自体は
    /// ページ側のボタンの寸法（btnW/btnH）に合わせてあるので、その矩形に
    /// 内接する円があちらの円と同じ大きさになる。短い辺に合わせるのは、
    /// 寸法が正方形でない回に円がはみ出さないため。
    /// </summary>
    public static double HoverRadius(double width, double height)
    {
        var w = double.IsFinite(width) && width > 0 ? width : 0;
        var h = double.IsFinite(height) && height > 0 ? height : 0;
        return Math.Min(w, h) / 2;
    }

    /// <summary>
    /// 歯車のホバーの円盤の直径。muse.ai のサイドバーの実物を
    /// スクリーンショットで画素計測した値（2026-12-22）。ボタン
    /// 72×45 に対して円盤は直径35のベタ単色（#28292B、背景
    /// #181819 の上）で、グラデーションは無い。直径はボタンの
    /// 高さに比例する（35/45）として、幅を超える回は幅に止める。
    /// </summary>
    public static double HoverDiscDiameter(double width, double height)
    {
        var w = double.IsFinite(width) && width > 0 ? width : 0;
        var h = double.IsFinite(height) && height > 0 ? height : 0;
        if (w <= 0 || h <= 0) return 0;
        return Math.Min(w, h * (35.0 / 45.0));
    }

    /// <summary>各要素の左端。すべてバーの左端からの距離。</summary>
    public sealed record Plan(
        double GearX, double StopX, double OrbCenterX, double OrbX,
        double DictationX, double CallX, double PanelX);

    /// <param name="railX">サイドバーの縦線の位置。無い回は0。</param>
    public static Plan Compute(double width, double railX = 0)
    {
        var w = double.IsFinite(width) && width > 0 ? width : 0;
        // 線が面を潰すほど右にある回は線を信じない。列の線は左寄りに
        // しか居ないので、それ以外は別の縦線を拾った回だ
        var left = double.IsFinite(railX) && railX > 0 && railX < w - 320 ? railX : 0;
        // 狭い窓では面の真ん中より、通話とパネルが重ならない方を先に守る
        var cx = Math.Min((left + w) / 2, Math.Max(w / 2, w - 164));
        // 停止は線の右へ。左の列の中に置くと歯車と列を奪い合う
        var stopX = Math.Max(SideInset + SideHit + 2, left > 0 ? left + 10 : 0);
        return new Plan(
            GearX: SideInset,
            StopX: stopX,
            OrbCenterX: cx,
            OrbX: cx - OrbHit / 2,
            DictationX: cx - CallOffset - CallSize / 2,
            CallX: cx + CallOffset - CallSize / 2,
            PanelX: w - SideInset - SideHit);
    }
}
