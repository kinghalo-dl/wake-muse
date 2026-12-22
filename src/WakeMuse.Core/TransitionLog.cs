namespace WakeMuse.Core;

/// <summary>
/// 状態遷移のログ行を組み立てる共通の受け口。書くのは変化した
/// 瞬間だけだ。
///
/// 通話や音声入力の不具合は「どの状態のまま固まったか」が
/// 分からないと切り分けられないのに、監視の周期（150〜700ms）
/// ごとに書くとログが同じ行で埋まり、常時負荷にもなる。
/// だから呼ぶ側は今の状態を何回渡してもよく、ここが前回と
/// 比べて、変わった回にだけ1行を返す。探索の空振りも同じ形で、
/// 同じ空振りが続く間は1行だけ、見つかった瞬間に「何回空振り
/// したか」を添えて1行返す。
///
/// 中身は入れない。状態の名前と、呼ぶ側が明示的に渡した要約
/// （件数、理由の短い語、所要時間）だけが残る。チャットの本文や
/// 書きかけや発話を要約に入れてはいけない。要約は1行に畳んで
/// 長さを切るが、それはログの形を守るためで、中身を隠す
/// 手当てではない。
///
/// 時刻は呼ぶ側が渡す（テストで時間を進められるように）。
/// 書く先もここは知らない。アプリ側の StateLog が既存の
/// Log.Write へ流す。
/// </summary>
public sealed class TransitionLog
{
    readonly object _lock = new();
    readonly Dictionary<string, Channel> _channels = new(StringComparer.Ordinal);

    sealed class Channel
    {
        public string? State;
        public long SinceMs;
        public string? MissKey;
        public int Misses;
        public long MissSinceMs;
    }

    /// <summary>
    /// 今の状態を申告する。前回と同じなら null（書くものは無い）。
    /// 変わった回は「前の状態に何msいたか」を含む1行を返す。
    /// <paramref name="summary"/> は件数や理由の短い要約だけ。
    /// </summary>
    public string? Note(string channel, string state, long nowMs, string? summary = null)
    {
        if (channel.Length == 0 || state.Length == 0) return null;
        lock (_lock)
        {
            var c = Of(channel);
            if (c.State == state) return null;
            var line = c.State is null
                ? $"state {channel}: {state}"
                : $"state {channel}: {c.State} -> {state} (after {Math.Max(0, nowMs - c.SinceMs)}ms)";
            c.State = state;
            c.SinceMs = nowMs;
            return line + Suffix(summary);
        }
    }

    /// <summary>
    /// 探索が空振りした。同じ空振り（同じ channel と key）が続く間は
    /// 最初の1行だけを返し、あとは数えるだけにする。周期の監視から
    /// 毎回呼んでよい。
    /// </summary>
    public string? Miss(string channel, string key, long nowMs, string? summary = null)
    {
        if (channel.Length == 0 || key.Length == 0) return null;
        lock (_lock)
        {
            var c = Of(channel);
            if (c.MissKey == key)
            {
                c.Misses++;
                return null;
            }
            // 別の空振りへ移った回は、前の空振りの畳みを先に言い切る
            var closed = CloseMiss(c, channel, nowMs, found: false);
            c.MissKey = key;
            c.Misses = 1;
            c.MissSinceMs = nowMs;
            var line = $"miss {channel}: {key}" + Suffix(summary);
            return closed is null ? line : closed + "\n" + line;
        }
    }

    /// <summary>
    /// 探していたものが見つかった。空振りが無かった回は何も返さず、
    /// 空振りの後なら回数と所要を添えた1行を返す。
    /// </summary>
    public string? Found(string channel, long nowMs, string? summary = null)
    {
        if (channel.Length == 0) return null;
        lock (_lock)
        {
            var c = Of(channel);
            var line = CloseMiss(c, channel, nowMs, found: true);
            return line is null ? null : line + Suffix(summary);
        }
    }

    /// <summary>今の状態。診断の要約用で、書く判断には使わない。</summary>
    public string? Current(string channel)
    {
        lock (_lock) return _channels.TryGetValue(channel, out var c) ? c.State : null;
    }

    /// <summary>全部の経路の今の状態を1行に。固まった回の要約に添える。</summary>
    public string Snapshot()
    {
        lock (_lock)
        {
            var parts = _channels
                .Where(p => p.Value.State is not null || p.Value.MissKey is not null)
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Key + "=" + (p.Value.State ?? "-")
                             + (p.Value.MissKey is null ? "" : $"!{p.Value.MissKey}x{p.Value.Misses}"));
            var text = string.Join(" ", parts);
            return text.Length == 0 ? "(no state yet)" : text;
        }
    }

    Channel Of(string channel)
    {
        if (!_channels.TryGetValue(channel, out var c))
            _channels[channel] = c = new Channel();
        return c;
    }

    static string? CloseMiss(Channel c, string channel, long nowMs, bool found)
    {
        if (c.MissKey is null) return null;
        var line = $"{(found ? "found" : "miss-end")} {channel}: {c.MissKey} "
                   + $"misses={c.Misses} for={Math.Max(0, nowMs - c.MissSinceMs)}ms";
        c.MissKey = null;
        c.Misses = 0;
        return line;
    }

    /// <summary>要約は1行に畳んで切る。改行が混ざるとログの1行1件が崩れる。</summary>
    static string Suffix(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return "";
        var one = string.Join(" ", summary.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (one.Length > 160) one = one[..160] + "…";
        return " " + one;
    }
}
