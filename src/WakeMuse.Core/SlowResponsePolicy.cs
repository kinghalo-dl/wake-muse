namespace WakeMuse.Core;

/// <summary>
/// 返事が来ない読み込みを待ち切らずに、1回だけ出し直す。
///
/// 503 の回は返事までに約8秒かかり、普段の読み込みは1秒に満たない
/// （2026-12-22 実機ログ。返事だけなら172〜235ms）。最初は3秒で置き、
/// 出し直した回が187msで返ったので1秒へ縮めた。出し直した先も詰まる
/// ことはあるので、2回目は最後まで待ち、失敗が返れば WebReloadPolicy の
/// 間隔に戻る。向こうを叩き続ける形にはしない。
///
/// 2026-12-24 に6秒へ戻した。1秒では「遅いだけの正常な読み込み」まで
/// 切り捨てて出し直す形になり、混んでいる朝に2回とも（06:43・07:04）
/// 出し直した先が固まった。遅いだけの回は最後まで待つ方が、起きにくい。
/// 本当に返事が無い回は6秒で見切る。
/// </summary>
public sealed class SlowResponsePolicy
{
    public const int WaitMs = 6000;
    bool _used;

    /// <summary>
    /// チャットのページだけを対象にする。ログインの途中は、出し直すと
    /// 送った内容や手順が失われるので触らない。
    /// </summary>
    public bool ShouldWatch(string? url, bool redirected) =>
        !_used && !redirected && ChatUrl.IsMuseUrl(url) && ChatUrl.ChatMark(url) is not null;

    /// <summary>出し直しを1回使う。もう使っていれば false。</summary>
    public bool Take()
    {
        if (_used) return false;
        return _used = true;
    }

    /// <summary>読めた。次に詰まった回はまた1回だけ使える。</summary>
    public void OnSuccess() => _used = false;
}
