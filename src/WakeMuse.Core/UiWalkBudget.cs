namespace WakeMuse.Core;

/// <summary>
/// UI Automation の木の走査に掛ける上限。返した要素数だけでは
/// 足りない。
///
/// 名前で絞る回は、返る要素が0件でも木を全部歩く。要素1つごとに
/// 相手のプロセスへの往復が入るので、ブラウザや表計算のように
/// 要素が数万ある画面では、深さの上限があっても走査が分単位に
/// なりうる。その間 GUI のレーンは埋まり、緊急停止も取り消しの
/// 口が無いまま走査の終わりを待つことになる。だから歩いた数と
/// 時間の両方で打ち切り、打ち切ったことは結果に明示する。
/// 黙って部分結果を返すと「その要素は無い」という嘘になる。
///
/// 時刻は呼ぶ側が渡す（テストで時間を進められるように）。
/// </summary>
public sealed class UiWalkBudget
{
    public const int DefaultMaxVisited = 4000;
    public const int DefaultTimeoutMs = 8000;
    /// <summary>要素を探す1回の走査。待ちの側が繰り返すので、1回は短く切る。</summary>
    public const int FindMaxVisited = 6000;
    public const int FindTimeoutMs = 4000;

    readonly int _maxVisited;
    readonly long _deadlineMs;
    readonly Func<long> _nowMs;
    readonly long _startedMs;

    public UiWalkBudget(int maxVisited, int timeoutMs, Func<long> nowMs)
    {
        _maxVisited = Math.Max(1, maxVisited);
        _nowMs = nowMs;
        _startedMs = nowMs();
        _deadlineMs = _startedMs + Math.Max(1, timeoutMs);
    }

    public int Visited { get; private set; }
    /// <summary>打ち切った理由（"visited" か "time"）。最後まで歩けたら null。</summary>
    public string? TruncatedBy { get; private set; }
    public long ElapsedMs => Math.Max(0, _nowMs() - _startedMs);
    public int MaxVisited => _maxVisited;

    /// <summary>
    /// 要素を1つ歩く前に呼ぶ。false なら、もう歩いてはいけない。
    /// 一度打ち切ったら、後の呼び出しもずっと false のままにする。
    /// 兄弟や別の根で数え直すと、上限が根の数だけ増えてしまう。
    /// </summary>
    public bool TryVisit()
    {
        if (TruncatedBy is not null) return false;
        if (Visited >= _maxVisited)
        {
            TruncatedBy = "visited";
            return false;
        }
        if (_nowMs() >= _deadlineMs)
        {
            TruncatedBy = "time";
            return false;
        }
        Visited++;
        return true;
    }
}
