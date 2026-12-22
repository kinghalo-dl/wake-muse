using System.Diagnostics;
using System.Text;

namespace WakeMuse.BridgeEngine;

/// <summary>末尾を残す上限付きログ。長いジョブが延々と喋ってもメモリは増え続けない。</summary>
public sealed class LogBuffer
{
    readonly object _lock = new();
    readonly StringBuilder _text = new();
    readonly int _capacity;
    long _totalChars;

    public LogBuffer(int capacityChars = 256 * 1024) =>
        _capacity = Math.Max(1024, capacityChars);

    public bool Truncated { get { lock (_lock) return _totalChars > _text.Length; } }

    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_lock)
        {
            _totalChars += text.Length;
            _text.Append(text);
            // 毎回切り詰めると長い出力で O(n^2) になるので、少し溢れてからまとめて落とす
            if (_text.Length > _capacity + _capacity / 4)
                _text.Remove(0, _text.Length - _capacity);
        }
    }

    public void AppendLine(string text) => Append(text + "\n");

    public string Tail(int maxChars = 4000)
    {
        lock (_lock)
        {
            var length = Math.Min(_text.Length, Math.Max(0, maxChars));
            return length == 0 ? "" : _text.ToString(_text.Length - length, length);
        }
    }

    public string All() { lock (_lock) return _text.ToString(); }
}

/// <summary>
/// キャンセルと「確定（コミット）」を同じ錠で直列化する。
///
/// 期限や緊急停止は、記録を書き換えるだけでは意味が無い。中身が止まること、
/// そして「止めたはずなのに裏で書き終えていた」が起きないことが要る。
/// ここでは取り消しと確定のどちらが先かを錠で決め切る。
/// 取り消しが先なら TryCommit は何もせず false を返し、確定が先なら
/// その確定処理が終わるまで取り消しは待つ。半端な状態は生まれない。
/// </summary>
internal sealed class CancellationCoordinator
{
    readonly object _lock = new();
    readonly CancellationTokenSource _cts = new();
    CancelReason _reason = CancelReason.None;

    public CancellationToken Token => _cts.Token;
    public CancelReason Reason { get { lock (_lock) return _reason; } }
    public bool IsCancelled => Reason != CancelReason.None;

    /// <summary>最初の理由が勝つ。コールバック（プロセスを落とす等）は錠の外で走らせる</summary>
    public bool TryCancel(CancelReason reason)
    {
        lock (_lock)
        {
            if (_reason != CancelReason.None) return false;
            _reason = reason;
        }
        try { _cts.Cancel(); }
        catch { /* コールバック側の例外で停止処理自体を落とさない */ }
        return true;
    }

    /// <summary>
    /// 取り消されていなければ確定処理を実行して true。処理は錠の中で走るので、
    /// 名前変更のような短い操作だけを渡すこと。
    /// </summary>
    public bool TryCommit(Action commit)
    {
        lock (_lock)
        {
            if (_reason != CancelReason.None) return false;
            commit();
            return true;
        }
    }
}

/// <summary>
/// 仕事の中身へ渡すもの。期限・緊急停止・ジョブ打ち切りは全部ここの
/// Token に届き、登録したプロセスは Token を見ていない仕事でも落とされる。
/// </summary>
public sealed class WorkContext
{
    readonly CancellationCoordinator _coordinator;
    readonly object _stopLock = new();
    readonly List<Action> _stopActions = new();
    readonly List<int> _processIds = new();
    readonly Action<string, double?> _reportProgress;

    internal WorkContext(string id, string kind, CancellationCoordinator coordinator,
        LogBuffer log, Action<string, double?> reportProgress)
    {
        Id = id;
        Kind = kind;
        _coordinator = coordinator;
        Log = log;
        _reportProgress = reportProgress;
        // 仕事が Token を見ていなくても、登録済みのものは取り消しと同時に落とす
        _coordinator.Token.Register(RunStopActions);
    }

    public string Id { get; }
    public string Kind { get; }
    public CancellationToken Token => _coordinator.Token;
    public CancelReason CancelReason => _coordinator.Reason;
    public bool IsCancellationRequested => _coordinator.IsCancelled;
    public LogBuffer Log { get; }

    public IReadOnlyList<int> ProcessIds
    {
        get { lock (_stopLock) return _processIds.ToArray(); }
    }

    public void ThrowIfCancelled()
    {
        if (_coordinator.IsCancelled) throw new OperationCanceledException(Token);
    }

    public void LogLine(string text) => Log.AppendLine(text);

    /// <summary>ジョブの進み具合。状態確認とジョブ照会にそのまま出る</summary>
    public void ReportProgress(string text, double? percent = null) =>
        _reportProgress(text, percent);

    /// <summary>
    /// 取り消されていなければ確定処理（ファイルの名前変更など）を行って true。
    /// 緊急停止の後で書き終える、という形をここで潰す。
    /// </summary>
    public bool TryCommit(Action commit) => _coordinator.TryCommit(commit);

    /// <summary>
    /// 取り消し時に走らせる後始末を登録する。既に取り消されていたらその場で走る。
    /// プロセスツリーを落とす、入力を離す、といった「止めるための実作業」用。
    /// </summary>
    public IDisposable RegisterStopAction(Action stop)
    {
        var runNow = false;
        lock (_stopLock)
        {
            if (_coordinator.IsCancelled) runNow = true;
            else _stopActions.Add(stop);
        }
        if (runNow)
        {
            try { stop(); } catch { }
            return new NoopDisposable();
        }
        return new StopRegistration(this, stop);
    }

    /// <summary>状態表示に出す PID の申告。エンジン外で起動した昇格プロセス用</summary>
    public void NoteProcessId(int pid)
    {
        lock (_stopLock) if (!_processIds.Contains(pid)) _processIds.Add(pid);
    }

    internal void RunStopActions()
    {
        Action[] actions;
        lock (_stopLock)
        {
            actions = _stopActions.ToArray();
            _stopActions.Clear();
        }
        foreach (var action in actions)
        {
            try { action(); } catch { /* 1件の失敗で残りの停止をやめない */ }
        }
    }

    /// <summary>出力パイプで詰まらないプロセス実行。詳細は ProcessRunner</summary>
    public Task<ProcessRunResult> RunProcessAsync(ProcessSpec spec) =>
        ProcessRunner.RunAsync(this, spec);

    sealed class NoopDisposable : IDisposable { public void Dispose() { } }

    sealed class StopRegistration(WorkContext owner, Action stop) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._stopLock) owner._stopActions.Remove(stop);
        }
    }
}

internal static class ProcessTree
{
    /// <summary>
    /// ツリーごと終了できたときだけ true。権限等でツリー終了が例外になったら
    /// 本体だけは試すが、成功扱いにはしない。本体が落ちても子が孤児で
    /// 残っている形がまさにこれで（2026-12-19 実機、昇格 sleep の内側が残った）、
    /// ここで true を返すと呼び出し側が「止まった」と報告してしまう。
    /// 本当に全部落ちたかは TrackedProcessTree の生存確認で決める。
    /// </summary>
    public static bool TryKill(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch
        {
            try { process.Kill(); } catch { }
            return false;
        }
    }

    public static bool IsAlive(int pid, DateTime? expectedStartUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (expectedStartUtc is not null)
            {
                try
                {
                    var start = process.StartTime.ToUniversalTime();
                    if (Math.Abs((start - expectedStartUtc.Value).TotalSeconds) > 2) return false;
                }
                catch { /* 開始時刻が読めない（昇格プロセス等）なら、生きている側に倒す */ }
            }
            return true;
        }
        catch { return false; }
    }

    public static bool TryKillById(int pid, DateTime? expectedStartUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            if (expectedStartUtc is not null)
            {
                // PID の再利用で無関係なプロセスを落とさない
                try
                {
                    var start = process.StartTime.ToUniversalTime();
                    if (Math.Abs((start - expectedStartUtc.Value).TotalSeconds) > 2) return false;
                }
                catch { /* 開始時刻が読めない環境では PID だけで判断する */ }
            }
            return TryKill(process);
        }
        catch { return false; }
    }
}
