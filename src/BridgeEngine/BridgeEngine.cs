namespace WakeMuse.BridgeEngine;

/// <summary>
/// 操作エンジンの中核。レーン別のスケジューリング、バックグラウンドジョブ、
/// そして非常用（状態確認・緊急停止・ログ確認・再起動）を持つ。
/// UI にも中継（PocketBase 等）にも依存しない。仕事の中身はデリゲートで受け取り、
/// 結果を中継へどう書くかは統合側が決める。
///
/// 先行実装で見つかった穴への対処は、設計の形そのものに入れてある。
///
/// 1. 実行の所有権。「実行中かどうか」を示す共有フラグは存在しない。
///    実行中は ID を鍵にした表で持ち、終わった実行は表の項目が自分自身の
///    ときだけ取り除く。古い実行の後始末が新しい実行の状態を消すことは無い。
///    緊急停止は、止めた実行が全部畳むまで拾い直しを止める。畳めないまま
///    上限を過ぎて報告が戻っても、拾い直しは止まったままで、畳んだ瞬間に
///    自動で再開する。だから停止の直後に古い命令と新しい命令は並行しない。
/// 2. 期限は中身に届く。期限・緊急停止・打ち切りは同じ取り消し経路を通り、
///    Token が仕事へ届くと同時に、登録済みプロセスのツリーも落とされる。
///    ファイルの確定は TryCommit で取り消しと直列化するので、
///    止めた後に裏で書き終えることは無い。
/// 3. 再起動は緊急停止を通す。しかも再起動の錠を先に掛けるので、
///    停止と再起動の隙間に新しい命令が滑り込むことも無い。
/// 4. 非常用は本道を借りない。状態確認・ログ・停止・再起動はスケジューラを
///    一切通らず、中継への書き込みは IEmergencyRelay という別口を使う。
///    書き込みに失敗した件数は報告に入り、部分失敗は成功にならない。
/// </summary>
public sealed class BridgeEngine
{
    readonly EngineOptions _options;
    readonly object _gate = new();
    readonly List<Record> _queue = new();
    readonly Dictionary<string, Record> _running = new(StringComparer.Ordinal);
    readonly List<Record> _finished = new(); // 新しい順
    readonly SemaphoreSlim _emergencyLock = new(1, 1);
    long _seq;
    int _generation;
    /// <summary>緊急停止で止めたが、まだ畳んでいない実行。これが空になるまで拾わない</summary>
    readonly HashSet<string> _mustFold = new(StringComparer.Ordinal);
    bool _restarting;

    public BridgeEngine(EngineOptions? options = null) => _options = options ?? new EngineOptions();

    bool DispatchSuspendedLocked => _mustFold.Count > 0 || _restarting;

    string? SuspendedReasonLocked =>
        _restarting ? "再起動中"
        : _mustFold.Count > 0 ? $"緊急停止で止めた実行 {_mustFold.Count} 件がまだ畳んでいません"
        : null;

    // ── 投入 ─────────────────────────────────────────────────────────────────

    /// <summary>命令を入れて、完了を待てるハンドルを返す。拾うかどうかの判定はこの呼び出しの中で済む</summary>
    public ExecutionHandle Submit(ExecutionRequest request,
        Func<WorkContext, Task<WorkOutcome>> work) => Enqueue(request, work, isJob: false);

    public Task<ExecutionResult> SubmitAsync(ExecutionRequest request,
        Func<WorkContext, Task<WorkOutcome>> work) => Submit(request, work).Completion;

    /// <summary>
    /// 長い作業をジョブとして登録し、番号をすぐ返す。既定では jobs レーンで
    /// 同時実行無制限・期限なしなので、本道のキューに居座らず、GUI の要らない
    /// 作業で撮影や入力を奪うことも無い。進み具合・ログ末尾・打ち切りは後から聞ける。
    /// 直列にしたい場合などは、送る側が Lane や MaxConcurrent を指定すればその通りになる。
    /// </summary>
    public JobHandle StartJob(ExecutionRequest request,
        Func<WorkContext, Task<WorkOutcome>> work) =>
        new(this, Enqueue(request, work, isJob: true));

    ExecutionHandle Enqueue(ExecutionRequest request,
        Func<WorkContext, Task<WorkOutcome>> work, bool isJob)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            var id = string.IsNullOrWhiteSpace(request.Id) ? NewIdLocked(isJob) : request.Id!;
            // 同じ ID が生きている間は二重実行しない（ポーリングの再拾い対策）
            if (_running.TryGetValue(id, out var running)) return new ExecutionHandle(this, running);
            var queued = _queue.FirstOrDefault(r => r.Id == id);
            if (queued is not null) return new ExecutionHandle(this, queued);

            var defaults = BridgeDefaults.ForKind(request.Kind);
            string lane;
            int maxConcurrent;
            bool exclusive;
            if (isJob && request.Lane is null)
            {
                lane = "jobs";
                maxConcurrent = request.MaxConcurrent ?? BridgeDefaults.Unlimited;
                exclusive = request.Exclusive ?? false;
            }
            else
            {
                lane = request.Lane ?? defaults.Lane;
                maxConcurrent = request.MaxConcurrent ?? defaults.MaxConcurrent;
                exclusive = request.Exclusive ?? defaults.Exclusive;
            }

            var record = new Record
            {
                Id = id,
                Kind = request.Kind,
                Purpose = request.Purpose,
                Lane = lane,
                IsJob = isJob,
                Priority = request.Priority,
                Timeout = request.Timeout,
                MaxConcurrent = Math.Max(1, maxConcurrent),
                Exclusive = exclusive,
                Seq = ++_seq,
                Generation = _generation,
                QueuedUtc = DateTime.UtcNow,
                Work = work,
                DescribeAccess = request.DescribeAccess,
                Log = new LogBuffer(_options.LogBufferChars),
            };
            record.Context = new WorkContext(record.Id, record.Kind, record.Coordinator,
                record.Log, (text, percent) =>
                {
                    lock (_gate)
                    {
                        record.Progress = text;
                        record.ProgressPercent = percent;
                    }
                });

            _queue.Add(record);
            if (request.QueueTimeout is { } queueTimeout)
            {
                record.QueueTimer = new Timer(_ => ExpireQueued(record), null,
                    queueTimeout, Timeout.InfiniteTimeSpan);
            }
            TryDispatchLocked();
            return new ExecutionHandle(this, record);
        }
    }

    string NewIdLocked(bool isJob)
    {
        var suffix = Guid.NewGuid().ToString("N")[..4];
        return isJob ? $"job-{++_seq:D4}-{suffix}" : $"cmd-{++_seq:D4}-{suffix}";
    }

    void ExpireQueued(Record record)
    {
        lock (_gate)
        {
            if (!_queue.Remove(record)) return; // 既に走り出しているか破棄済み
            FinishLocked(record, ExecutionStatus.QueueTimedOut, null,
                "待機期限を過ぎたため実行しませんでした");
            TryDispatchLocked();
        }
    }

    // ── スケジューリング ─────────────────────────────────────────────────────

    /// <summary>
    /// 拾えるものを全部拾う。判定は _gate の中で完結するので、
    /// 「走り出すと決めた」と「表に載った」の間に隙間は無い。
    /// 拾えない高優先度の命令が他レーンを塞ぐことも無い（頭で詰まらない）。
    /// </summary>
    void TryDispatchLocked()
    {
        if (DispatchSuspendedLocked) return;
        var ordered = _queue.OrderByDescending(r => r.Priority).ThenBy(r => r.Seq).ToList();
        foreach (var candidate in ordered)
        {
            var laneRunning = _running.Values.Where(r => r.Lane == candidate.Lane).ToList();
            if (laneRunning.Any(r => r.Exclusive)) continue;
            if (candidate.Exclusive && laneRunning.Count > 0) continue;
            if (laneRunning.Count >= candidate.MaxConcurrent) continue;

            _queue.Remove(candidate);
            candidate.QueueTimer?.Dispose();
            candidate.QueueTimer = null;
            candidate.Status = ExecutionStatus.Running;
            candidate.StartedUtc = DateTime.UtcNow;
            _running[candidate.Id] = candidate;
            if (candidate.Timeout is { } timeout)
            {
                // 期限は記録ではなく取り消し経路へ入れる。Token が仕事に届き、
                // 登録済みプロセスも同時に落とされる
                candidate.TimeoutTimer = new Timer(
                    _ => candidate.Coordinator.TryCancel(CancelReason.Timeout), null,
                    timeout, Timeout.InfiniteTimeSpan);
            }
            _ = Task.Run(() => ExecuteAsync(candidate));
        }
    }

    async Task ExecuteAsync(Record record)
    {
        WorkOutcome? outcome = null;
        string? error = null;
        var cancelledByException = false;
        var blocked = false;
        try
        {
            // 「触ってよい範囲」はここ、実行の直前の1か所だけで判定する。
            // 経路ごとに散らすと後で足した経路から漏れる。範囲がオフなら
            // 申告の組み立てもしないので、今までの動きは変わらない。
            // 非常用はスケジューラを通らないため、ここには来ない。
            var policy = _options.AccessPolicy?.Invoke() ?? AccessPolicy.Off;
            if (policy.Enabled)
            {
                AccessSubject? subject = null;
                string? describeError = null;
                try { subject = record.DescribeAccess?.Invoke(); }
                catch (Exception ex) { describeError = ex.Message; }
                var decision = describeError is not null
                    ? new AccessDecision(false,
                        "scope_denied: この命令が何に触るかを確かめられなかったため、"
                        + $"範囲がオンの間は実行しません（{describeError}）。\n"
                        + AccessScope.DescribePolicy(policy))
                    : AccessScope.Check(policy, subject, record.Kind);
                if (!decision.Allowed)
                {
                    blocked = true;
                    outcome = new WorkOutcome { ExitCode = -1, Stderr = decision.Denial ?? "scope_denied" };
                    record.Log.AppendLine(decision.Denial ?? "scope_denied");
                }
            }
            if (!blocked)
                outcome = await record.Work(record.Context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (record.Coordinator.IsCancelled)
        {
            cancelledByException = true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            record.Log.AppendLine("[例外] " + ex);
        }
        finally
        {
            record.TimeoutTimer?.Dispose();
            record.TimeoutTimer = null;
        }

        lock (_gate)
        {
            // 所有権の確認。表の項目が自分自身でなければ、他人の状態には触らない
            if (_running.TryGetValue(record.Id, out var current) && ReferenceEquals(current, record))
                _running.Remove(record.Id);

            ExecutionStatus status;
            if (cancelledByException || (outcome?.WasCancelled == true && record.Coordinator.IsCancelled))
            {
                status = record.Coordinator.Reason switch
                {
                    CancelReason.Timeout => ExecutionStatus.TimedOut,
                    CancelReason.EmergencyStop => ExecutionStatus.EmergencyStopped,
                    _ => ExecutionStatus.Cancelled,
                };
            }
            else if (blocked) status = ExecutionStatus.Blocked;
            else if (error is not null) status = ExecutionStatus.Failed;
            // 取り消しより確定が先だった仕事は正常に返ってくる。その場合は仕事の申告を信じる
            else status = outcome!.ExitCode == 0 ? ExecutionStatus.Completed : ExecutionStatus.Failed;

            FinishLocked(record, status, outcome, error);
            // 畳み待ちの最後の1件なら、ここで拾い直しが自動で再開する
            _mustFold.Remove(record.Id);
            TryDispatchLocked();
        }
    }

    /// <summary>最終状態を確定して完了を通知する。_gate を持った状態で呼ぶこと</summary>
    void FinishLocked(Record record, ExecutionStatus status, WorkOutcome? outcome, string? error)
    {
        record.Status = status;
        record.FinishedUtc = DateTime.UtcNow;
        record.QueueTimer?.Dispose();
        record.QueueTimer = null;
        var result = new ExecutionResult
        {
            Id = record.Id,
            Kind = record.Kind,
            Lane = record.Lane,
            IsJob = record.IsJob,
            Status = status,
            ExitCode = outcome?.ExitCode ?? -1,
            Stdout = outcome?.Stdout ?? "",
            Stderr = outcome?.Stderr ?? (error ?? ""),
            Attachment = outcome?.Attachment,
            AttachmentName = outcome?.AttachmentName,
            AttachmentContentType = outcome?.AttachmentContentType,
            CancelReason = record.Coordinator.Reason,
            Error = error,
            QueuedUtc = record.QueuedUtc,
            StartedUtc = record.StartedUtc,
            FinishedUtc = record.FinishedUtc.Value,
            LogTail = record.Log.Tail(),
        };
        record.Result = result;
        _finished.RemoveAll(r => r.Id == record.Id);
        _finished.Insert(0, record);
        if (_finished.Count > _options.FinishedRetention)
            _finished.RemoveRange(_options.FinishedRetention, _finished.Count - _options.FinishedRetention);
        record.Completion.TrySetResult(result);
    }

    // ── 個別の取り消し・照会 ─────────────────────────────────────────────────

    /// <summary>1件だけ止める。待機中なら実行せず落とし、実行中なら取り消しを届ける</summary>
    public bool Cancel(string id, CancelReason reason = CancelReason.Caller)
    {
        Record? running = null;
        lock (_gate)
        {
            var queued = _queue.FirstOrDefault(r => r.Id == id);
            if (queued is not null)
            {
                _queue.Remove(queued);
                queued.Coordinator.TryCancel(reason);
                FinishLocked(queued, ExecutionStatus.Cancelled, null, "実行前に打ち切られました");
                TryDispatchLocked();
                return true;
            }
            _running.TryGetValue(id, out running);
        }
        if (running is null) return false;
        running.Coordinator.TryCancel(reason);
        running.Context.RunStopActions();
        return true;
    }

    public ExecutionSnapshot? Get(string id)
    {
        lock (_gate) return FindLocked(id) is { } r ? SnapshotLocked(r) : null;
    }

    public ExecutionResult? GetResult(string id)
    {
        lock (_gate) return FindLocked(id)?.Result;
    }

    /// <summary>ログ末尾。非常用なのでスケジューラを通らず、詰まっている最中でも即座に返る</summary>
    public string? GetLogTail(string id, int maxChars = 4000)
    {
        Record? record;
        lock (_gate) record = FindLocked(id);
        return record?.Log.Tail(maxChars);
    }

    /// <summary>ジョブを打ち切って、畳むまで（上限付きで）待つ</summary>
    public async Task<JobCancelReport> CancelJobAsync(string id, TimeSpan? foldGrace = null)
    {
        var before = Get(id);
        if (before is null) return new JobCancelReport { Found = false, Folded = false };
        Cancel(id, CancelReason.JobCancel);
        var grace = foldGrace ?? _options.DefaultEmergencyFoldGrace;
        Record? record;
        lock (_gate) record = FindLocked(id);
        if (record is not null)
            await Task.WhenAny(record.Completion.Task, Task.Delay(grace)).ConfigureAwait(false);
        var result = GetResult(id);
        return new JobCancelReport
        {
            Found = true,
            Folded = result is not null,
            Snapshot = Get(id),
            Result = result,
        };
    }

    Record? FindLocked(string id) =>
        _running.TryGetValue(id, out var r) ? r
        : _queue.FirstOrDefault(x => x.Id == id) ?? _finished.FirstOrDefault(x => x.Id == id);

    ExecutionSnapshot SnapshotLocked(Record r) => new()
    {
        Id = r.Id,
        Kind = r.Kind,
        Lane = r.Lane,
        Purpose = r.Purpose,
        IsJob = r.IsJob,
        Status = r.Status,
        Priority = r.Priority,
        QueuedUtc = r.QueuedUtc,
        StartedUtc = r.StartedUtc,
        FinishedUtc = r.FinishedUtc,
        Elapsed = r.StartedUtc is null ? null : (r.FinishedUtc ?? DateTime.UtcNow) - r.StartedUtc,
        Progress = r.Progress,
        ProgressPercent = r.ProgressPercent,
        ProcessIds = r.Context.ProcessIds,
        ExitCode = r.Result?.ExitCode,
    };

    // ── 非常用 ───────────────────────────────────────────────────────────────
    // ここから下はスケジューラを一切通らない。どれだけ重いジョブが居座っていても、
    // 状態確認とログは即座に返り、停止は直接取り消しへ入る。

    public EngineStatus GetStatus()
    {
        lock (_gate)
        {
            return new EngineStatus
            {
                Generation = _generation,
                DispatchSuspended = DispatchSuspendedLocked,
                SuspendedReason = SuspendedReasonLocked,
                Running = _running.Values.OrderBy(r => r.StartedUtc).Select(SnapshotLocked).ToList(),
                Queued = _queue.OrderByDescending(r => r.Priority).ThenBy(r => r.Seq)
                    .Select(SnapshotLocked).ToList(),
                Jobs = _running.Values.Concat(_queue).Concat(_finished)
                    .Where(r => r.IsJob).Select(SnapshotLocked).ToList(),
            };
        }
    }

    /// <summary>
    /// 緊急停止。待機中は全部破棄し、実行中（ジョブ含む）は全部取り消して
    /// 登録済みプロセスも落とす。古い実行が畳むまで拾い直しは止まる。
    /// 上限内に畳めなければ、その ID を報告に書いて戻る（拾い直しは止まったまま）。
    /// 中継への書き込みは別口（IEmergencyRelay）で、失敗した件数も報告に入る。
    /// </summary>
    public async Task<EmergencyStopReport> EmergencyStopAsync(EmergencyStopOptions? options = null)
    {
        options ??= new EmergencyStopOptions();
        await _emergencyLock.WaitAsync().ConfigureAwait(false);
        try { return await EmergencyStopCoreAsync(options).ConfigureAwait(false); }
        finally { _emergencyLock.Release(); }
    }

    async Task<EmergencyStopReport> EmergencyStopCoreAsync(EmergencyStopOptions options)
    {
        var started = DateTime.UtcNow;
        List<Record> running, discarded;
        int generation;
        lock (_gate)
        {
            generation = ++_generation;
            discarded = _queue.ToList();
            _queue.Clear();
            foreach (var record in discarded)
            {
                record.Coordinator.TryCancel(CancelReason.EmergencyStop);
                FinishLocked(record, ExecutionStatus.Discarded, null,
                    "緊急停止のため実行せず破棄しました");
            }
            running = _running.Values.ToList();
            // この集合が空になるまで TryDispatchLocked は何も拾わない。
            // 停止の直後に来た命令はキューで待つだけで、古い実行と並行しない
            foreach (var record in running) _mustFold.Add(record.Id);
        }

        foreach (var record in running)
        {
            record.Coordinator.TryCancel(CancelReason.EmergencyStop);
            // Token のコールバックでも走るが、仕事が何をしていても確実に落とすため明示的にも呼ぶ
            record.Context.RunStopActions();
        }

        if (running.Count > 0)
        {
            var all = Task.WhenAll(running.Select(r => r.Completion.Task));
            if (options.WaitIndefinitely) await all.ConfigureAwait(false);
            else
            {
                var grace = options.FoldGrace ?? _options.DefaultEmergencyFoldGrace;
                await Task.WhenAny(all, Task.Delay(grace)).ConfigureAwait(false);
            }
        }

        var notFolded = running.Where(r => !r.Completion.Task.IsCompleted).ToList();
        var logTails = running.Concat(discarded)
            .ToDictionary(r => r.Id, r => r.Log.Tail(options.LogTailChars));

        var relayFailures = new List<RelayFailure>();
        var relayAttempted = 0;
        var relay = _options.EmergencyRelay;
        if (relay is not null && options.ReportToRelay)
        {
            var items = discarded.Select(r => new EmergencyRelayItem
                {
                    ExecutionId = r.Id, Kind = r.Kind, IsJob = r.IsJob,
                    Status = ExecutionStatus.Discarded, Folded = true, LogTail = logTails[r.Id],
                })
                .Concat(running.Select(r => new EmergencyRelayItem
                {
                    ExecutionId = r.Id, Kind = r.Kind, IsJob = r.IsJob,
                    Status = r.Result?.Status ?? ExecutionStatus.Running,
                    Folded = r.Completion.Task.IsCompleted, LogTail = logTails[r.Id],
                }))
                .ToList();
            relayAttempted = items.Count;
            var timeout = options.RelayTimeout ?? _options.DefaultRelayTimeout;
            // 1件の遅さが全体を何倍にもしないよう並行で書き、件ごとに上限を付ける
            var outcomes = await Task.WhenAll(items.Select(async item =>
            {
                using var cts = new CancellationTokenSource(timeout);
                try
                {
                    await relay.ReportAsync(item, cts.Token).ConfigureAwait(false);
                    return (RelayFailure?)null;
                }
                catch (OperationCanceledException)
                {
                    return new RelayFailure(item.ExecutionId, $"中継への書き込みが {timeout.TotalSeconds:0.#} 秒で返りませんでした");
                }
                catch (Exception ex)
                {
                    return new RelayFailure(item.ExecutionId, $"{ex.GetType().Name}: {ex.Message}");
                }
            })).ConfigureAwait(false);
            relayFailures.AddRange(outcomes.OfType<RelayFailure>());
        }

        return new EmergencyStopReport
        {
            Generation = generation,
            Folded = notFolded.Count == 0,
            CancelledRunningIds = running.Select(r => r.Id).ToList(),
            DiscardedQueuedIds = discarded.Select(r => r.Id).ToList(),
            NotFoldedIds = notFolded.Select(r => r.Id).ToList(),
            LogTails = logTails,
            RelayConfigured = relay is not null,
            RelayAttempted = relayAttempted,
            RelayFailures = relayFailures,
            StartedUtc = started,
            FinishedUtc = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// 再起動。先に再起動の錠を掛けてから緊急停止を通すので、実行中のシェルが
    /// 残ったまま後継が立つことも、停止と再起動の隙間に命令が滑り込むことも無い。
    /// 実際の再起動（後継の起動と自プロセスの終了）は統合側のデリゲート。
    /// 成功したら拾い直しは止まったままになる。後継が立たずに継続する場合は
    /// ResumeIntake を呼ぶこと。
    /// </summary>
    public async Task<RestartReport> RestartAsync(Func<Task> restartAction, RestartOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(restartAction);
        options ??= new RestartOptions();
        lock (_gate) _restarting = true;
        var stop = await EmergencyStopAsync(options.Emergency).ConfigureAwait(false);
        if (!stop.Folded && !options.ProceedEvenIfNotFolded)
        {
            ResumeIntake();
            return new RestartReport
            {
                Stop = stop, RestartInvoked = false,
                Error = "畳めない実行が残っているため再起動しませんでした",
            };
        }
        try
        {
            await restartAction().ConfigureAwait(false);
            return new RestartReport { Stop = stop, RestartInvoked = true };
        }
        catch (Exception ex)
        {
            ResumeIntake(); // 後継が立たなかったなら、このプロセスで受け付けを戻す
            return new RestartReport
            {
                Stop = stop, RestartInvoked = false,
                Error = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    /// <summary>再起動の錠だけ外す。畳み待ちの実行が残っていれば、拾い直しはそちらで止まったまま</summary>
    public void ResumeIntake()
    {
        lock (_gate)
        {
            _restarting = false;
            TryDispatchLocked();
        }
    }

    // ── 内部レコード ─────────────────────────────────────────────────────────

    internal sealed class Record
    {
        public required string Id;
        public required string Kind;
        public string? Purpose;
        public required string Lane;
        public required bool IsJob;
        public required int Priority;
        public TimeSpan? Timeout;
        public required int MaxConcurrent;
        public required bool Exclusive;
        public required long Seq;
        public required int Generation;
        public required DateTime QueuedUtc;
        public required Func<WorkContext, Task<WorkOutcome>> Work;
        public Func<AccessSubject?>? DescribeAccess;
        public required LogBuffer Log;
        public readonly CancellationCoordinator Coordinator = new();
        public WorkContext Context = null!;
        public readonly TaskCompletionSource<ExecutionResult> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExecutionStatus Status = ExecutionStatus.Queued;
        public DateTime? StartedUtc;
        public DateTime? FinishedUtc;
        public string? Progress;
        public double? ProgressPercent;
        public ExecutionResult? Result;
        public Timer? TimeoutTimer;
        public Timer? QueueTimer;
    }
}

public sealed class ExecutionHandle
{
    readonly BridgeEngine _engine;
    readonly BridgeEngine.Record _record;

    internal ExecutionHandle(BridgeEngine engine, BridgeEngine.Record record)
    {
        _engine = engine;
        _record = record;
    }

    public string Id => _record.Id;
    public bool IsJob => _record.IsJob;
    public Task<ExecutionResult> Completion => _record.Completion.Task;
    public ExecutionSnapshot? Snapshot() => _engine.Get(Id);
    public string LogTail(int maxChars = 4000) => _record.Log.Tail(maxChars);
    public bool Cancel() => _engine.Cancel(Id);
}

public sealed class JobHandle
{
    readonly BridgeEngine _engine;
    readonly ExecutionHandle _handle;

    internal JobHandle(BridgeEngine engine, ExecutionHandle handle)
    {
        _engine = engine;
        _handle = handle;
    }

    /// <summary>後から照会・打ち切りに使うジョブ番号</summary>
    public string Id => _handle.Id;
    public Task<ExecutionResult> Completion => _handle.Completion;
    public ExecutionSnapshot? Snapshot() => _handle.Snapshot();
    public string LogTail(int maxChars = 4000) => _handle.LogTail(maxChars);
    public Task<JobCancelReport> CancelAsync(TimeSpan? foldGrace = null) =>
        _engine.CancelJobAsync(Id, foldGrace);
}
