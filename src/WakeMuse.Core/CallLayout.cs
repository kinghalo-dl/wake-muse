namespace WakeMuse.Core;

/// <summary>
/// 窓の割り振り（2026-12-20 モックv3、作者決定）。
///
/// 既定の姿は「チャットを開いた状態」そのもので、窓は 940 幅。普段は
/// チャットが全幅、通話が始まると左に拡大したミューズ・右に同じ
/// チャット、終わるとチャットが全幅へ戻る。窓自体は通話で動かさない。
/// 通話のたびに窓が広がったり元の位置へ戻ったりする前の形は、画面の
/// どこを見ていればいいかが毎回変わってしまう。
///
/// 通話中の配分はミューズ 280〜470、チャットは下限 360 を守って余りを
/// 全部受け取る。830 以上はミューズ 470 固定で余りは全部チャット
/// （静止画に近い面だけが際限なく粗くならない）、640〜830 はチャット
/// 360 を守りミューズが縮む（チャットは読める幅が要るが、ミューズは
/// 小さくてもミューズだ）、640 未満はチャットを自動で畳む。境目の
/// ドラッグは入れない。配分が窓幅だけで決まれば、覚える状態も
/// 取り違える操作も増えない。
///
/// 自動で畳んだ回だけ 660 以上で戻す。640 ちょうどで戻すと境目を
/// 少し行き来するたびにチャットが出たり消えたりするので、20 の
/// 遊びを持たせてある。手で畳んだ回は、窓を広げても勝手に戻さない。
///
/// ここは判定だけ。列の幅への反映・右の WebView の用意・狭い窓を
/// 広げる操作はアプリ側にあり、境界と往復は単体テストで固める。
/// </summary>
public sealed class CallLayout
{
    public const double DefaultWidth = 940;
    public const double MuseMin = 280;
    public const double MuseMax = 470;
    public const double ChatMin = 360;
    /// <summary>これ未満はチャットを自動で畳む。280＋360 そのまま。</summary>
    public const double FoldBelow = MuseMin + ChatMin;          // 640
    /// <summary>自動で畳んだチャットを戻す幅。境目の往復で瞬かない遊びつき。</summary>
    public const double RestoreAt = FoldBelow + 20;              // 660
    /// <summary>これ以上はミューズ 470 固定。470＋360 そのまま。</summary>
    public const double WideAt = MuseMax + ChatMin;              // 830

    /// <summary>ある窓幅での割り振り。畳んでいる間はミューズが全幅。</summary>
    public readonly record struct Plan(bool ChatVisible, double MuseWidth, double ChatWidth);

    public bool ChatOpen { get; private set; }
    /// <summary>窓の狭さで畳んだ回。手で畳んだ回と区別するのがここの仕事。</summary>
    public bool AutoFolded { get; private set; }
    /// <summary>
    /// 640 に届かないまま手で開いた回（作業領域自体が狭い・最大化した
    /// 小さい画面など）。狭い間は自動で畳み直さず、640 以上へ戻った
    /// 時点で普通の規則へ帰す。
    /// </summary>
    public bool OpenedNarrow { get; private set; }

    static double Clean(double w) => double.IsFinite(w) ? Math.Max(0, w) : 0;

    /// <summary>チャットが出ているときのミューズ幅。窓幅だけで決まる。</summary>
    public static double SplitMuseWidth(double windowWidth)
    {
        var w = Clean(windowWidth);
        if (w >= WideAt) return MuseMax;
        // 640〜830 はチャット 360 固定でミューズが縮む。640 未満で手で
        // 開いた回もミューズ 280 は守り、足りない分はチャットが負う
        return Math.Clamp(w - ChatMin, MuseMin, MuseMax);
    }

    /// <summary>通話の始まり。前の通話で畳んでいても、毎回ここから決める。</summary>
    public Plan Begin(double windowWidth)
    {
        var w = Clean(windowWidth);
        OpenedNarrow = false;
        AutoFolded = w < FoldBelow;
        ChatOpen = !AutoFolded;
        return Current(w);
    }

    /// <summary>
    /// 窓幅が変わった。自動で畳む／戻すのはここだけ。戻すのは自動で
    /// 畳んだ回に限るので、手で畳んだチャットは広げても出てこない。
    /// </summary>
    public Plan Resize(double windowWidth)
    {
        var w = Clean(windowWidth);
        if (w >= FoldBelow) OpenedNarrow = false;
        if (ChatOpen && w < FoldBelow && !OpenedNarrow)
        {
            ChatOpen = false;
            AutoFolded = true;
        }
        else if (!ChatOpen && AutoFolded && w >= RestoreAt)
        {
            ChatOpen = true;
            AutoFolded = false;
        }
        return Current(w);
    }

    /// <summary>今の状態のままの割り振り。状態は動かさない。</summary>
    public Plan Current(double windowWidth)
    {
        var w = Clean(windowWidth);
        if (!ChatOpen) return new Plan(false, w, 0);
        var muse = Math.Min(SplitMuseWidth(w), w);
        return new Plan(true, muse, w - muse);
    }

    public void FoldManually()
    {
        ChatOpen = false;
        AutoFolded = false;      // 手で畳んだ。広げても勝手に戻さない
        OpenedNarrow = false;
    }

    /// <param name="windowWidth">開く直前の窓幅。狭い窓はアプリ側が
    /// 作業領域に入る範囲で 640 まで広げてから、ここへ実幅を渡す。</param>
    public void OpenManually(double windowWidth)
    {
        ChatOpen = true;
        AutoFolded = false;
        OpenedNarrow = Clean(windowWidth) < FoldBelow;
    }
}

/// <summary>
/// 起動時の窓の大きさと位置。幅の上限は置かず、作業領域までだけに
/// 抑える（前の 900 上限は、広げた窓が次の起動で黙って縮む形だった）。
///
/// 既存設定の移行は1回だけ 940 へ広げて、画面内に収まるよう位置を
/// 寄せる。すでに 940 より広い窓は縮めない。移行済みの印が立った後は、
/// 作業領域で抑える以外は本人の大きさと位置をそのまま尊重する。
/// </summary>
public static class StartupGeometry
{
    public const double MinWidth = 380;

    /// <param name="saved">保存されていた窓（位置が無い回は呼び側が
    /// 中央の位置を入れて渡す）。</param>
    /// <param name="work">窓が載っているモニターの作業領域。</param>
    /// <param name="migrateToWide">移行の印がまだ無い回だけ true。</param>
    public static ExpansionGeometry.Rect Resolve(
        ExpansionGeometry.Rect saved, ExpansionGeometry.Rect work, bool migrateToWide)
    {
        var width = Math.Max(MinWidth,
            double.IsFinite(saved.Width) ? saved.Width : CallLayout.DefaultWidth);
        if (migrateToWide) width = Math.Max(width, CallLayout.DefaultWidth);
        if (work.Width > 0) width = Math.Min(width, Math.Max(MinWidth, work.Width));
        if (!migrateToWide || work.Width <= 0 || work.Height <= 0)
            return saved with { Width = width };

        // 広げた分で画面端からはみ出す回だけ、収まる所へ寄せる。
        // 高さも作業領域を超えていたらそこまで（寄せても入らないため）
        var height = Math.Min(saved.Height, work.Height);
        var left = Math.Clamp(saved.Left, work.Left,
            Math.Max(work.Left, work.Left + work.Width - width));
        var top = Math.Clamp(saved.Top, work.Top,
            Math.Max(work.Top, work.Top + work.Height - height));
        return new ExpansionGeometry.Rect(left, top, width, height);
    }
}

/// <summary>
/// 通話スクリプト（CallScript）が返す診断文字列のうち、窓側が
/// 受け取る分。判定そのものは画面側にあり、ここは mode= と end= と
/// reason= の印を読むだけだ。構造化された欄が無い間の受け口なので、
/// 印が無ければ分からないまま（null）にして、それらしく埋めない。
/// </summary>
public readonly record struct CallDiag(string Mode, bool? EndFound, string Reason)
{
    /// <summary>
    /// 公式の終了ボタンが特定できず、画面側がカード表示に留めている回。
    /// 自前の終了ボタンも同じ特定に頼るので、アバターだけの表示に
    /// 進むと通話を切る口が無くなる。窓側は理由を1行出すだけで、
    /// 表示を戻したり進めたりはしない（特定できた次の apply で
    /// 画面側が自分でアバターへ進む）。
    /// </summary>
    public bool CardWithoutEnd => Mode == "card" && EndFound == false;

    public static CallDiag Parse(string? diag)
    {
        var mode = "";
        var reason = "";
        bool? end = null;
        foreach (var token in (diag ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("mode=", StringComparison.Ordinal))
                mode = token["mode=".Length..];
            else if (token.StartsWith("reason=", StringComparison.Ordinal))
                reason = token["reason=".Length..];
            else if (token == "end=ok") end = true;
            else if (token == "end=none") end = false;
        }
        return new CallDiag(mode, end, reason);
    }
}

/// <summary>
/// 通話開始の覆いをいつ外すか（2026-12-22 作者指摘「通話起動時に、
/// 一瞬元の通話画面が映ってからCSSが適用されてた」）。
///
/// 前の作りは公式カードが出た最初の観測で覆いを外していた。ところが
/// 画面側は、アバターがまだ見つからない回と終了ボタンが特定できない回に
/// 公式カードの表示へ落として、次の apply でアバターへ進む。覆いを外した
/// 直後から見張りの周期が700msへ緩むので、その間ずっと公式カードが
/// 見えていた。一瞬どころか、周期の分だけ確実に見える作りだった。
///
/// ここでは「カードが出た」ではなく「アバターだけの形になっていることを
/// 画面側が確かめた」時点で外す。カード表示へ落ちる判定も覆いの下で
/// 済ませ、猶予を過ぎたらカード表示で確定してから外す。どちらでも
/// 切り替わりは見えない。猶予はカードが出てから数える。アバターは
/// たいてい最初の観測で見つかるので、猶予が効くのは受け皿の回だけだ。
/// </summary>
public static class CallReveal
{
    /// <summary>
    /// アバターの登場と終了ボタンの特定を覆いの下で待つ上限。公式側の
    /// 登場アニメーションと映像の準備はたいてい1秒以内に落ち着く。
    /// 長くし過ぎると、受け皿の回に声だけが先に聞こえる時間が伸びる。
    /// </summary>
    public const int CoverGraceMs = 3000;

    public enum Decision { Hold, Avatar, Card }

    /// <param name="presented">画面側が今出している形（avatar / card / 空）。</param>
    /// <param name="formOk">その形になっていることを画面側が確かめたか。
    /// アバターなら、アバターが見えていて、隠したはずの操作系が本当に
    /// 見えていないことまでを含む。印を付けた事実だけでは足りない
    /// （公式側のCSSに負けて操作系が残る回を、確かめたことにはしない）。</param>
    /// <param name="msSinceCard">公式カードが最初に見えてからの時間。</param>
    public static Decision Decide(string? presented, bool formOk, long msSinceCard) =>
        presented == "avatar" && formOk ? Decision.Avatar
        : msSinceCard >= CoverGraceMs ? Decision.Card
        : Decision.Hold;
}
