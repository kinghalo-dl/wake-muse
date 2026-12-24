namespace WakeMuse.Core;

/// <summary>
/// 左の列（線と歯車の寄せ先）をいつ探し、読めなかった回をどう扱うか。
///
/// 前は2秒ごとに毎回探し、読めなければその場で線を消していた。起動は
/// 前回の正しい位置から始まるのに、ページが描ける前の空振りがそれを
/// 消し、描けてから置き直すので、バーが崩れて戻るように見えた
/// （2026-12-22 実機ログ）。
///
/// 一方で、窓を狭めた回や通話で左が縮んだ回は、向こうの列が本当に
/// 無くなる。だから「読めない＝保つ」とは決めず、幅が変わった回は
/// すぐ従い、同じ幅の回は続けて読めなかったときだけ消す。
/// </summary>
public sealed class RailSyncGate
{
    /// <summary>落ち着いた直後は列が後から描ける回があるので、この間は消さない。</summary>
    public const int GraceMs = 3000;
    public const int ConfirmMisses = 2;
    /// <summary>読めないまま探し直す回数の上限。姿が変わればまた数え直す。</summary>
    public const int MaxRetries = 20;

    string _signature = "";
    bool _due = true;
    int _misses, _retries;
    double _width;

    /// <summary>ページが新しく描けた。前の文書の数え方は持ち越さない。</summary>
    public void OnSettled() { _due = true; _misses = 0; _retries = 0; }

    /// <summary>軽い読み取りの要約から、重い探索が要るかを決める。</summary>
    public bool ShouldScan(string signature)
    {
        if (signature != _signature) { _signature = signature; _due = true; _retries = 0; }
        return _due;
    }

    /// <summary>
    /// 探した結果を受け、画面へ当ててよいかを返す。false の回は
    /// 今の姿のまま残し、少し置いて探し直す。
    /// </summary>
    /// <param name="railFound">左端の列の線が読めた。</param>
    /// <param name="listLost">今出している一覧の線が、今回は読めなかった。</param>
    /// <param name="width">ページの幅。</param>
    /// <param name="sinceSettledMs">ページが描けてからの時間。</param>
    /// <param name="confirmed">
    /// ページ側の見張りが既に変化を知らせていて、この探索が2つ目の
    /// 読みとして一致した回。一覧の喪失は、数え直しを待つと帯の
    /// 切り替えがページの閉じから遅れて段になって見えた
    /// （2026-12-24 作者）。読みが2つ揃うことが、回数の代わり。
    /// </param>
    public bool Judge(bool railFound, bool listLost, double width, long sinceSettledMs,
        bool confirmed = false)
    {
        if (railFound && (!listLost || confirmed))
        {
            _due = false; _misses = 0; _retries = 0; _width = width;
            return true;
        }
        _due = ++_retries < MaxRetries;
        _misses++;
        var resized = _width > 0 && Math.Abs(width - _width) > 1;
        if (!resized && (_misses < ConfirmMisses || sinceSettledMs < GraceMs)) return false;
        _width = width;
        // 一覧だけが閉じた回は、列の線が読めているのでこれで確定
        if (railFound) { _due = false; _misses = 0; }
        return true;
    }
}
