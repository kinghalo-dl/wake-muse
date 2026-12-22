namespace WakeMuse.Core;

/// <summary>
/// 所有者窓の中央へ置く計算。WPF の CenterOwner だけに任せないのは、
/// 所有者が画面の端にいる回や、置く窓の方が背の高い回に、題名や
/// 下の保存ボタンが作業領域の外へ出たままになるためだ。
///
/// そもそもの不具合（設定が開くたび26pxずれる）は、位置も開始位置も
/// 指定していなかったことが原因だった。Left/Top が NaN のまま
/// Manual で出すと、置く場所は Windows の既定配置に落ちて、同じ
/// アプリの窓を少しずつ斜め下へずらして並べる（カスケード）。
/// 26px はその刻みで、所有者を付けていても開始位置を指定しない
/// 限り寄ってはこない。
///
/// 単位は全部同じもの（WPF の DIP）で渡すこと。モニターの作業領域は
/// 物理ピクセルで返ってくるので、呼ぶ側で換算してから入れる。
/// </summary>
public static class WindowPlacement
{
    public readonly record struct Rect(double Left, double Top, double Width, double Height)
    {
        public double Right => Left + Width;
        public double Bottom => Top + Height;
    }

    /// <summary>
    /// 所有者の中央へ寄せて、作業領域の中へ収める。作業領域より
    /// 大きい窓は左上を合わせる（題名と閉じる手が先に見える方が、
    /// 中央に置いて両端が切れるよりましなため）。
    /// 値が壊れている回（NaN、無限、大きさ0）は、作業領域の左上へ
    /// 落とす。置き場所の計算で窓が消える方が悪い。
    /// </summary>
    public static (double Left, double Top) CenterOnOwner(
        Rect owner, double width, double height, Rect workArea)
    {
        if (!Finite(workArea.Left, workArea.Top, workArea.Width, workArea.Height)
            || workArea.Width <= 0 || workArea.Height <= 0)
            return (0, 0);
        if (!Finite(owner.Left, owner.Top, owner.Width, owner.Height, width, height)
            || owner.Width <= 0 || owner.Height <= 0 || width <= 0 || height <= 0)
            return (workArea.Left, workArea.Top);

        var left = owner.Left + (owner.Width - width) / 2;
        var top = owner.Top + (owner.Height - height) / 2;
        return (ClampAxis(left, width, workArea.Left, workArea.Width),
                ClampAxis(top, height, workArea.Top, workArea.Height));
    }

    static double ClampAxis(double position, double size, double areaStart, double areaSize) =>
        size >= areaSize
            ? areaStart
            : Math.Clamp(position, areaStart, areaStart + areaSize - size);

    static bool Finite(params double[] values) => values.All(double.IsFinite);
}
