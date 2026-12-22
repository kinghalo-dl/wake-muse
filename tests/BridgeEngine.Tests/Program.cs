using System.Diagnostics;
using System.Runtime.InteropServices;
using WakeMuse.BridgeEngine;

// 並行の話を、タイミング頼みではなく同期プリミティブで競合を作って捕まえるテスト。
// 「少し待って、たぶん走っていない」ではなく、仕事を門（Gate）で確実に止めた状態を作り、
// その状態でエンジンの表がどうなっているかを見る。拾うかどうかの判定は投入の呼び出しの中で
// 同期的に済むので、状態確認の結果は決定的になる。
// 時間が出てくるのは「期限そのもの」を試す場合と、確実に止まっている仕事に対する
// 猶予の満了だけで、どちらも結果が揺れない形にしてある。

if (args.Length > 0 && args[0] == "--helper") return Helper.Run(args);

var tests = new (string Name, Func<Task> Run)[]
{
    ("緊急停止の直後に次の命令が古い実行と並行しない", Tests.EmergencyStopDoesNotOverlap),
    ("待機分は全部破棄され、仕事は一度も走らない", Tests.QueuedAllDiscarded),
    ("片方の完了がもう片方の実行状態を消さない（所有権）", Tests.CompletionKeepsOtherRunning),
    ("長いジョブの間も撮影・シェル・非常用が通る", Tests.LongJobDoesNotBlockOtherLanes),
    ("ジョブの進み具合・ログ末尾・打ち切り", Tests.JobProgressLogAndCancel),
    ("期限で協調的な仕事が本当に止まる", Tests.TimeoutStopsCooperativeWork),
    ("期限でプロセスツリーが本当に落ちる", Tests.TimeoutKillsProcessTree),
    ("期限がファイル書き込みに届き、宛先が元のまま残る", Tests.TimeoutReachesFileWrite),
    ("緊急停止の後でファイルが書き終えられない", Tests.EmergencyStopBeatsFileWrite),
    ("確定が先なら取り消しが待つ（半端な状態を作らない）", Tests.CommitWinsCleanly),
    ("子がパイプを掴んでも戻り、子は生かしたまま報告する", Tests.PipeHeldByChildReturns),
    ("パイプを掴んだ子を落とす指定もできる", Tests.PipeHeldByChildKillPolicy),
    ("再起動は実行中のシェルを落としてから進み、隙間に命令が入らない", Tests.RestartStopsShellFirst),
    ("畳めなくても再起動へ進み、その旨が報告に残る", Tests.RestartProceedsWhenNotFolded),
    ("中継への書き込み失敗を数えて、成功と言わない", Tests.RelayFailuresCounted),
    ("中継が返らなくても上限で見切って失敗として数える", Tests.RelayHangCounted),
    ("優先度と到着順で拾う", Tests.PriorityOrder),
    ("同時実行数は送る側が命令ごとに上書きできる", Tests.MaxConcurrentOverride),
    ("入力操作は排他で、撮影はその間も通る", Tests.ExclusiveGui),
    ("待機期限を過ぎた命令は実行せず落とす", Tests.QueueTimeoutDrops),
    ("同じ ID は二重実行しない", Tests.DuplicateId),
    ("本道に強制期限は無い", Tests.NoForcedTimeout),
    ("ログは上限付きで末尾が残る", Tests.LogBufferBounded),
    ("緊急停止の報告にログ末尾が入る", Tests.EmergencyReportHasLogTail),
    ("親だけ落ちて子が孤児で残ったら、残ったPIDを出して成功と言わない", Tests.OrphanedChildReported),
    ("観測した子孫まで落として、生存確認で初めて全部止まったと言う", Tests.TrackedTreeFullyStopped),
    ("範囲がオフなら今までどおり（申告の組み立てもしない）", ScopeTests.OffMeansUnchanged),
    ("範囲がオンなら中身に入る前に断り、理由と範囲を返す", ScopeTests.OnBlocksBeforeWork),
    ("パスの回り込み（..・リンク・同名の頭・自分の設定）", ScopeTests.PathBypasses),
    ("シェルは既定で止まり、許可した頭の1行だけ通る", ScopeTests.ShellIsHonest),
    ("アプリは名前・題名・場所で、動詞はカテゴリで", ScopeTests.AppsAndVerbs),
    ("スクリプトもアプリとして登録でき、インタプリタ丸ごとは通らない", ScopeTests.ScriptsAreApps),
    ("非常用は範囲の外（閉じていても止められる）", ScopeTests.EmergencyStaysOutside),
    ("判定は実行の直前で、設定の変更もその場で効く", ScopeTests.SubjectReadAtExecution),
};

// 触った部分だけ回せるように、名前の部分一致で絞れる
if (args.Length > 0)
    tests = tests.Where(t => args.Any(a => t.Name.Contains(a))).ToArray();

var passed = 0;
var failed = new List<string>();
foreach (var (name, run) in tests)
{
    var watch = Stopwatch.StartNew();
    try
    {
        var task = run();
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(25))) != task)
            throw new TimeoutException("25秒で終わりませんでした（詰まりの疑い）");
        await task;
        passed++;
        Console.WriteLine($"  OK   {name}  ({watch.ElapsedMilliseconds}ms)");
    }
    catch (Exception ex)
    {
        failed.Add(name);
        Console.WriteLine($"  NG   {name}\n{Indent(ex.ToString())}");
    }
}
Console.WriteLine($"\n{passed}/{tests.Length} 件通過" + (failed.Count == 0 ? "" : $"、失敗 {failed.Count} 件"));
return failed.Count == 0 ? 0 : 1;

static string Indent(string text) =>
    string.Join("\n", text.Split('\n').Select(line => "       " + line.TrimEnd('\r')));

static class Check
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new Exception("確認失敗: " + message);
    }
    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: 期待 {expected}、実際 {actual}");
    }
    public static void Contains(string needle, string haystack, string what)
    {
        if (!haystack.Contains(needle))
            throw new Exception($"{what} に「{needle}」がありません: {haystack[..Math.Min(300, haystack.Length)]}");
    }
    public static async Task Eventually(Func<bool> condition, string message, int seconds = 5)
    {
        var limit = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < limit)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new Exception("時間内に成立しませんでした: " + message);
    }
}

/// <summary>仕事を確実に止めておく門。開けるまで仕事はそこから先へ進まない</summary>
sealed class Gate
{
    readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Wait => _tcs.Task;
    public bool IsOpen => _tcs.Task.IsCompleted;
    public void Open() => _tcs.TrySetResult();
}

sealed class Order
{
    readonly object _lock = new();
    readonly List<string> _items = new();
    public void Add(string item) { lock (_lock) _items.Add(item); }
    public List<string> Items { get { lock (_lock) return _items.ToList(); } }
}

sealed class FakeRelay(Func<EmergencyRelayItem, CancellationToken, Task> behaviour) : IEmergencyRelay
{
    public List<EmergencyRelayItem> Items { get; } = new();
    public Task ReportAsync(EmergencyRelayItem item, CancellationToken ct)
    {
        lock (Items) Items.Add(item);
        return behaviour(item, ct);
    }
}

/// <summary>最初の塊だけ返し、次で止まって取り消しを待つストリーム（遅いダウンロードの代わり）</summary>
sealed class StallingStream(Gate stalled) : Stream
{
    int _reads;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (++_reads == 1)
        {
            buffer.Span[..4].Fill((byte)'x');
            return 4;
        }
        stalled.Open();
        await Task.Delay(Timeout.Infinite, ct); // 取り消しが届くまで返らない
        return 0;
    }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

static class Tests
{
    static ExecutionRequest Req(string id, string kind = "shell", int priority = 0,
        TimeSpan? timeout = null, TimeSpan? queueTimeout = null, int? maxConcurrent = null) => new()
    {
        Id = id, Kind = kind, Priority = priority, Timeout = timeout,
        QueueTimeout = queueTimeout, MaxConcurrent = maxConcurrent,
    };

    /// <summary>取り消しが届くまで居座る、素直な仕事</summary>
    static Func<WorkContext, Task<WorkOutcome>> Cooperative(Gate entered) => async ctx =>
    {
        entered.Open();
        await Task.Delay(Timeout.Infinite, ctx.Token);
        return WorkOutcome.Ok();
    };

    static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>失敗したときに、原因がその出力だけで分かるだけの材料を出す</summary>
    static string Describe(ExecutionResult? result, ProcessRunResult? run)
    {
        var parts = new List<string>();
        if (result is not null)
            parts.Add($"状態={result.Status} 終了コード={result.ExitCode} 理由={result.CancelReason} "
                + $"エラー={result.Error ?? "(なし)"} 標準エラー={Trim(result.Stderr)}");
        if (run is null) parts.Add("プロセス実行の結果なし（起動で落ちた可能性）");
        else
            parts.Add($"親PID={run.ProcessId} 終了コード={run.ExitCode} 取り消し={run.WasCancelled} "
                + $"パイプ保持={run.OutputPipeHeldByDescendant} 観測した子孫=[{string.Join(",", run.DescendantPids)}] "
                + $"落とした子孫=[{string.Join(",", run.DescendantsKilled)}] 観測回数={run.DescendantScans} "
                + $"観測エラー={run.DescendantScanError ?? "(なし)"} 所要={run.Duration.TotalMilliseconds:0}ms "
                + $"標準出力={Trim(run.Stdout)} 標準エラー={Trim(run.Stderr)}");
        if (result is not null) parts.Add("ログ末尾: " + Trim(result.LogTail, 600));
        return string.Join(" | ", parts);
    }

    static string Trim(string? text, int max = 300)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(空)";
        var one = text.Replace("\r", " ").Replace("\n", " / ").Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }

    static ProcessSpec HelperSpec(string mode,
        DetachedChildPolicy policy = DetachedChildPolicy.LeaveRunning, Action<int>? onStarted = null)
    {
        var (file, arguments) = Helper.SelfCommand(mode);
        return new ProcessSpec
        {
            FileName = file,
            Arguments = arguments,
            OutputDrainGrace = TimeSpan.FromMilliseconds(300),
            DescendantScanInterval = TimeSpan.FromMilliseconds(50),
            ChildPolicy = policy,
            OnStarted = onStarted,
        };
    }

    static int? ReportedChild(ProcessRunResult? run)
    {
        var match = System.Text.RegularExpressions.Regex.Match(run?.Stdout ?? "", @"child=(\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value) : null;
    }

    /// <summary>片づけ。観測できた子孫と、親が申告した子の両方を落とす</summary>
    static void Cleanup(ProcessRunResult? run)
    {
        var pids = new List<int>(run?.DescendantPids ?? Array.Empty<int>());
        if (ReportedChild(run) is { } child) pids.Add(child);
        foreach (var pid in pids.Distinct())
            try { Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { }
    }

    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bridge-engine-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ── 本命の競合 ───────────────────────────────────────────────────────────

    public static async Task EmergencyStopDoesNotOverlap()
    {
        var engine = new BridgeEngine();
        var order = new Order();
        var entered = new Gate();
        var release = new Gate();

        // 取り消しを一切見ない仕事。門を開けるまで絶対に畳まない
        var old = engine.Submit(Req("old"), async ctx =>
        {
            order.Add("old-start");
            entered.Open();
            await release.Wait;
            order.Add("old-end");
            ctx.ThrowIfCancelled();
            return WorkOutcome.Ok();
        });
        await entered.Wait;

        // 仕事が門で止まっているので、猶予は必ず満了し、結果は決定的
        var report = await engine.EmergencyStopAsync(
            new EmergencyStopOptions { FoldGrace = TimeSpan.FromMilliseconds(200) });
        Check.True(!report.Folded, "畳めていない旨が報告に出る");
        Check.Equal("old", string.Join(",", report.NotFoldedIds), "畳めていない ID");
        Check.True(!report.FullySucceeded, "畳めていない停止を成功と言わない");

        // 停止の直後に来た命令。同じレーンも別レーンも、古い実行が畳むまでは走らない
        var next = engine.Submit(Req("next"), _ =>
        {
            order.Add("next-start");
            return Task.FromResult(WorkOutcome.Ok("done"));
        });
        var capture = engine.Submit(Req("shot", "capture"), _ =>
        {
            order.Add("shot-start");
            return Task.FromResult(WorkOutcome.Ok());
        });
        var status = engine.GetStatus();
        Check.True(status.DispatchSuspended, "拾い直しが止まっている");
        Check.Equal("old", string.Join(",", status.Running.Select(r => r.Id)), "走っているのは古い実行だけ");
        Check.Equal(2, status.Queued.Count, "新しい2件は待機");
        Check.True(!order.Items.Contains("next-start"), "新しい命令はまだ走り出していない");

        release.Open();
        var oldResult = await old.Completion;
        Check.Equal(ExecutionStatus.EmergencyStopped, oldResult.Status, "古い実行の最終状態");
        Check.Equal("done", (await next.Completion).Stdout, "畳んだ後は自動で再開する");
        await capture.Completion;
        var items = order.Items;
        Check.True(items.IndexOf("old-end") < items.IndexOf("next-start"),
            $"順序が重なっていない: {string.Join(" -> ", items)}");
        Check.True(!engine.GetStatus().DispatchSuspended, "停止の錠は畳んだ時点で外れる");
    }

    public static async Task QueuedAllDiscarded()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var runs = 0;
        engine.Submit(Req("blocker"), Cooperative(entered));
        await entered.Wait;
        var queued = Enumerable.Range(1, 4).Select(i => engine.Submit(Req($"q{i}"), _ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(WorkOutcome.Ok());
        })).ToList();
        var job = engine.StartJob(new ExecutionRequest { Id = "job-queued", Lane = "shell" }, _ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(WorkOutcome.Ok());
        });

        var report = await engine.EmergencyStopAsync();
        Check.True(report.Folded, "素直な仕事は畳む");
        Check.Equal(5, report.DiscardedQueuedIds.Count, "待機分はジョブ含め全部破棄");
        Check.Equal(0, runs, "破棄された仕事は一度も走っていない");
        foreach (var handle in queued)
            Check.Equal(ExecutionStatus.Discarded, (await handle.Completion).Status, "待機分の最終状態");
        Check.Equal(ExecutionStatus.Discarded, (await job.Completion).Status, "待機ジョブの最終状態");
        Check.Equal(0, engine.GetStatus().Queued.Count, "キューは空");
    }

    public static async Task CompletionKeepsOtherRunning()
    {
        var engine = new BridgeEngine();
        var aEntered = new Gate(); var aRelease = new Gate();
        var bEntered = new Gate(); var bRelease = new Gate();
        var a = engine.Submit(Req("a"), async _ => { aEntered.Open(); await aRelease.Wait; return WorkOutcome.Ok(); });
        var b = engine.Submit(Req("b", "capture"), async _ => { bEntered.Open(); await bRelease.Wait; return WorkOutcome.Ok(); });
        await Task.WhenAll(aEntered.Wait, bEntered.Wait);

        aRelease.Open();
        await a.Completion;
        var status = engine.GetStatus();
        Check.Equal("b", string.Join(",", status.Running.Select(r => r.Id)),
            "a の後始末は b の実行状態を消さない");
        Check.True(status.IsExecuting, "共有フラグ方式ならここが false に化けていた");
        bRelease.Open();
        await b.Completion;
    }

    public static async Task LongJobDoesNotBlockOtherLanes()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var job = engine.StartJob(new ExecutionRequest { Kind = "shell", Purpose = "長いビルド" },
            Cooperative(entered));
        await entered.Wait;
        Check.True(job.Id.StartsWith("job-"), $"ジョブ番号がすぐ返る: {job.Id}");

        // ジョブが居座っている最中に、撮影も本道のシェルも普通に終わる
        var shot = await engine.SubmitAsync(Req("shot", "capture"),
            _ => Task.FromResult(WorkOutcome.Ok("1024x600")));
        var shell = await engine.SubmitAsync(Req("quick"),
            _ => Task.FromResult(WorkOutcome.Ok("ok")));
        Check.Equal(ExecutionStatus.Completed, shot.Status, "撮影が通る");
        Check.Equal(ExecutionStatus.Completed, shell.Status, "シェルが通る");

        var status = engine.GetStatus(); // 非常用はスケジューラを通らない
        Check.Equal(job.Id, string.Join(",", status.Running.Select(r => r.Id)), "残っているのはジョブだけ");
        Check.True(status.Jobs.Any(j => j.Id == job.Id && j.Purpose == "長いビルド"), "状態確認にジョブが出る");
        await job.CancelAsync();
    }

    public static async Task JobProgressLogAndCancel()
    {
        var engine = new BridgeEngine();
        var reported = new Gate();
        var job = engine.StartJob(new ExecutionRequest { Purpose = "書き出し" }, async ctx =>
        {
            ctx.ReportProgress("3/10 フレーム", 30);
            ctx.LogLine("frame 3 done");
            reported.Open();
            await Task.Delay(Timeout.Infinite, ctx.Token);
            return WorkOutcome.Ok();
        });
        await reported.Wait;

        var snapshot = engine.Get(job.Id)!;
        Check.Equal("3/10 フレーム", snapshot.Progress, "進み具合");
        Check.Equal(30.0, snapshot.ProgressPercent!.Value, "進み具合の割合");
        Check.Contains("frame 3 done", engine.GetLogTail(job.Id)!, "ジョブのログ末尾");

        var cancel = await job.CancelAsync();
        Check.True(cancel is { Found: true, Folded: true }, "打ち切りで畳む");
        Check.Equal(ExecutionStatus.Cancelled, cancel.Result!.Status, "打ち切りの最終状態");
        Check.Contains("frame 3 done", cancel.Result.LogTail, "結果にもログ末尾が残る");
    }

    // ── 期限が中身に届くか ───────────────────────────────────────────────────

    public static async Task TimeoutStopsCooperativeWork()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var finished = new Gate();
        var handle = engine.Submit(Req("slow", timeout: TimeSpan.FromMilliseconds(200)), async ctx =>
        {
            entered.Open();
            try { await Task.Delay(Timeout.Infinite, ctx.Token); }
            finally { finished.Open(); }
            return WorkOutcome.Ok();
        });
        await entered.Wait;
        var result = await handle.Completion;
        Check.Equal(ExecutionStatus.TimedOut, result.Status, "期限の最終状態");
        Check.True(finished.IsOpen, "記録だけではなく仕事の中身が終わっている");
    }

    public static async Task TimeoutKillsProcessTree()
    {
        var engine = new BridgeEngine();
        ProcessRunResult? run = null;
        try
        {
            // 期限は、.NET の起動と子の観測が済むだけの余裕を取る。ここで見たいのは
            // 期限の速さではなく、期限が来たときにツリーが本当に落ちること
            var result = await engine.SubmitAsync(Req("proc", timeout: TimeSpan.FromSeconds(3)),
                async ctx =>
                {
                    run = await ctx.RunProcessAsync(HelperSpec("tree"));
                    return run.ToWorkOutcome();
                });
            Check.True(result.Status == ExecutionStatus.TimedOut,
                $"期限の最終状態: 期待 TimedOut、実際 {result.Status}。{Describe(result, run)}");
            Check.True(run!.WasCancelled, "プロセス実行が取り消しを受けた。" + Describe(result, run));
            Check.True(run.DescendantPids.Count > 0,
                "子を観測できている（親の申告は child=" + ReportedChild(run) + "）。" + Describe(result, run));
            foreach (var pid in run.DescendantPids)
                await Check.Eventually(() => !Alive(pid), $"子プロセス {pid} が落ちている");
            if (ReportedChild(run) is { } child)
                await Check.Eventually(() => !Alive(child), $"親が申告した子 {child} も落ちている");
        }
        finally { Cleanup(run); }
    }

    public static async Task TimeoutReachesFileWrite()
    {
        var engine = new BridgeEngine();
        var dir = TempDir();
        var path = Path.Combine(dir, "out.bin");
        await File.WriteAllTextAsync(path, "元の内容");
        var stalled = new Gate();

        var handle = engine.Submit(Req("file1", "file", timeout: TimeSpan.FromMilliseconds(300)),
            async ctx =>
            {
                await CancellableFileWriter.WriteAsync(ctx, path, new StallingStream(stalled));
                return WorkOutcome.Ok();
            });
        await stalled.Wait; // 書き込みの途中で確実に止まっている
        var result = await handle.Completion;
        Check.Equal(ExecutionStatus.TimedOut, result.Status, "期限の最終状態");
        Check.Equal("元の内容", await File.ReadAllTextAsync(path), "宛先は元のまま");
        Check.Equal(0, Directory.GetFiles(dir, "*.tmp-*").Length, "一時ファイルが残らない");
    }

    public static async Task EmergencyStopBeatsFileWrite()
    {
        var engine = new BridgeEngine();
        var dir = TempDir();
        var path = Path.Combine(dir, "out.bin");
        await File.WriteAllTextAsync(path, "元の内容");
        var stalled = new Gate();
        engine.Submit(Req("file1", "file"), async ctx =>
        {
            await CancellableFileWriter.WriteAsync(ctx, path, new StallingStream(stalled));
            return WorkOutcome.Ok();
        });
        await stalled.Wait;

        var report = await engine.EmergencyStopAsync();
        Check.True(report.Folded, "書き込みが畳んだ");
        Check.Equal("元の内容", await File.ReadAllTextAsync(path),
            "緊急停止の後で書き終えていない");
        Check.Equal(0, Directory.GetFiles(dir, "*.tmp-*").Length, "一時ファイルが残らない");
    }

    public static async Task CommitWinsCleanly()
    {
        var engine = new BridgeEngine();
        var dir = TempDir();
        var path = Path.Combine(dir, "out.txt");
        var inCommit = new Gate();
        using var releaseCommit = new ManualResetEventSlim();
        var committed = false;

        var handle = engine.Submit(Req("file1", "file"), ctx =>
        {
            // 確定の最中に門で止める。この間、取り消しは錠の外で待つしかない
            committed = ctx.TryCommit(() =>
            {
                inCommit.Open();
                releaseCommit.Wait();
                File.WriteAllText(path, "完成品");
            });
            return Task.FromResult(committed ? WorkOutcome.Ok() : WorkOutcome.Fail("取り消し済み"));
        });
        await inCommit.Wait;
        var stopping = Task.Run(() => engine.EmergencyStopAsync());
        releaseCommit.Set();

        var result = await handle.Completion;
        await stopping;
        Check.True(committed, "先に始まった確定は最後まで通る");
        Check.Equal("完成品", await File.ReadAllTextAsync(path), "半端なファイルにならない");
        Check.Equal(ExecutionStatus.Completed, result.Status, "確定が勝った仕事の申告を信じる");
    }

    // ── 出力パイプ ───────────────────────────────────────────────────────────

    public static async Task PipeHeldByChildReturns()
    {
        var engine = new BridgeEngine();
        ProcessRunResult? run = null;
        try
        {
            var watch = Stopwatch.StartNew();
            var result = await engine.SubmitAsync(Req("daemon"), async ctx =>
            {
                run = await ctx.RunProcessAsync(HelperSpec("pipe-child"));
                return run.ToWorkOutcome();
            });
            Check.True(watch.Elapsed < TimeSpan.FromSeconds(10),
                $"子の寿命（{Helper.ChildSeconds}秒）を待たずに戻る: {watch.ElapsedMilliseconds}ms");
            Check.True(result.Status == ExecutionStatus.Completed,
                $"親の終了が正: 期待 Completed、実際 {result.Status}。{Describe(result, run)}");
            Check.Contains("parent-done", run!.Stdout, "親の出力は回収できている");
            Check.True(run.OutputPipeHeldByDescendant,
                "子がパイプを掴んでいる旨が出る。" + Describe(result, run));
            Check.True(run.DescendantPids.Count > 0,
                "子の PID が分かる（親の申告は child=" + ReportedChild(run) + "）。" + Describe(result, run));
            Check.True(run.DescendantPids.Any(Alive), "既定では子（常駐）を生かす");
            Check.Contains("子はそのまま生かしてあります", run.Note(), "報告の一言");

            // 次の命令も普通に通る。キューは詰まっていない
            var next = await engine.SubmitAsync(Req("next"), _ => Task.FromResult(WorkOutcome.Ok("ok")));
            Check.Equal("ok", next.Stdout, "キューが詰まっていない");
        }
        finally { Cleanup(run); }
    }

    public static async Task PipeHeldByChildKillPolicy()
    {
        var engine = new BridgeEngine();
        ProcessRunResult? run = null;
        try
        {
            var result = await engine.SubmitAsync(Req("daemon"), async ctx =>
            {
                run = await ctx.RunProcessAsync(
                    HelperSpec("pipe-child", DetachedChildPolicy.KillDescendants));
                return run.ToWorkOutcome();
            });
            Check.True(run is not null, "プロセスが起動している。" + Describe(result, run));
            Check.True(run!.OutputPipeHeldByDescendant,
                "子がパイプを掴んでいた。" + Describe(result, run));
            Check.True(run.DescendantsKilled.Count > 0,
                "送る側の指定で子を落とした（親の申告は child=" + ReportedChild(run) + "）。"
                + Describe(result, run));
            foreach (var pid in run.DescendantsKilled)
                await Check.Eventually(() => !Alive(pid), $"子プロセス {pid} が落ちている");
            if (ReportedChild(run) is { } child)
                await Check.Eventually(() => !Alive(child), $"親が申告した子 {child} も落ちている");
        }
        finally { Cleanup(run); }
    }

    // ── 再起動と中継 ─────────────────────────────────────────────────────────

    public static async Task RestartStopsShellFirst()
    {
        var engine = new BridgeEngine();
        var started = new Gate();
        var pid = 0;
        var shell = engine.Submit(Req("shell1"), async ctx =>
        {
            var run = await ctx.RunProcessAsync(
                HelperSpec("sleep", onStarted: p => { pid = p; started.Open(); }));
            return run.ToWorkOutcome();
        });
        // 起動で落ちたら、門を待ち続けて25秒で詰まったことにするのではなく、その場で理由を出す
        if (await Task.WhenAny(started.Wait, shell.Completion) != started.Wait)
            throw new Exception("シェルが起動しませんでした。" + Describe(await shell.Completion, null));
        Check.True(Alive(pid), "シェルが走っている");

        var aliveDuringRestart = true;
        ExecutionHandle? sneaked = null;
        var report = await engine.RestartAsync(() =>
        {
            aliveDuringRestart = Alive(pid);
            // 再起動の最中に来た命令は、錠が掛かっているので走り出さない
            sneaked = engine.Submit(Req("sneak"), _ => Task.FromResult(WorkOutcome.Ok("ran")));
            return Task.CompletedTask;
        });
        Check.True(!aliveDuringRestart, "再起動の時点でシェルは既に落ちている");
        Check.True(report is { RestartInvoked: true, Stop.Folded: true }, "停止を通してから再起動した");
        Check.Equal("sneak", string.Join(",", engine.GetStatus().Queued.Select(q => q.Id)),
            "隙間の命令は待機のまま");
        engine.ResumeIntake(); // 後継が立たず継続する場合はここで戻す
        Check.Equal("ran", (await sneaked!.Completion).Stdout, "受け付けを戻せば走る");
    }

    public static async Task RestartProceedsWhenNotFolded()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var release = new Gate();
        engine.Submit(Req("stuck"), async ctx =>
        {
            entered.Open();
            await release.Wait;
            ctx.ThrowIfCancelled();
            return WorkOutcome.Ok();
        });
        await entered.Wait;

        var invoked = false;
        var report = await engine.RestartAsync(() => { invoked = true; return Task.CompletedTask; },
            new RestartOptions
            {
                Emergency = new EmergencyStopOptions { FoldGrace = TimeSpan.FromMilliseconds(200) },
            });
        Check.True(invoked, "畳めないからこそ再起動する");
        Check.True(!report.Stop.Folded && !report.FullySucceeded, "畳めなかった旨は報告に残る");
        Check.Equal("stuck", string.Join(",", report.Stop.NotFoldedIds), "畳めていない ID");
        release.Open();
    }

    public static async Task RelayFailuresCounted()
    {
        var relay = new FakeRelay((item, _) => item.ExecutionId == "q1"
            ? Task.CompletedTask
            : throw new HttpRequestException("接続できません"));
        var engine = new BridgeEngine(new EngineOptions { EmergencyRelay = relay });
        var entered = new Gate();
        engine.Submit(Req("blocker"), Cooperative(entered));
        await entered.Wait;
        engine.Submit(Req("q1"), _ => Task.FromResult(WorkOutcome.Ok()));
        engine.Submit(Req("q2"), _ => Task.FromResult(WorkOutcome.Ok()));

        var report = await engine.EmergencyStopAsync();
        Check.Equal(3, report.RelayAttempted, "書こうとした件数");
        Check.Equal(2, report.RelayFailureCount, "失敗した件数");
        Check.True(report.Folded && !report.FullySucceeded,
            "停止自体は通っても、中継が書けなければ成功と言わない");
        Check.Contains("3 件中 2 件失敗", report.Summary(), "要約に件数が出る");
        Check.True(relay.Items.Any(i => i.ExecutionId == "blocker" && i.Folded), "実行中分も書こうとする");
    }

    public static async Task RelayHangCounted()
    {
        var relay = new FakeRelay(async (_, ct) => await Task.Delay(Timeout.Infinite, ct));
        var engine = new BridgeEngine(new EngineOptions { EmergencyRelay = relay });
        var entered = new Gate();
        engine.Submit(Req("blocker"), Cooperative(entered));
        await entered.Wait;

        var report = await engine.EmergencyStopAsync(new EmergencyStopOptions
        {
            RelayTimeout = TimeSpan.FromMilliseconds(200),
        });
        Check.Equal(1, report.RelayFailureCount, "返らない中継は失敗として数える");
        Check.Contains("返りませんでした", report.RelayFailures[0].Error, "失敗の理由");
    }

    // ── 送る側の指定 ─────────────────────────────────────────────────────────

    public static async Task PriorityOrder()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var release = new Gate();
        var order = new Order();
        engine.Submit(Req("blocker"), async _ => { entered.Open(); await release.Wait; return WorkOutcome.Ok(); });
        await entered.Wait;
        Func<string, Func<WorkContext, Task<WorkOutcome>>> work = name => _ =>
        {
            order.Add(name);
            return Task.FromResult(WorkOutcome.Ok());
        };
        var handles = new[]
        {
            engine.Submit(Req("low1"), work("low1")),
            engine.Submit(Req("high", priority: 10), work("high")),
            engine.Submit(Req("mid", priority: 5), work("mid")),
            engine.Submit(Req("low2"), work("low2")),
        };
        release.Open();
        await Task.WhenAll(handles.Select(h => h.Completion));
        Check.Equal("high,mid,low1,low2", string.Join(",", order.Items), "優先度の高い順、同値は到着順");
    }

    public static async Task MaxConcurrentOverride()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var release = new Gate();
        engine.Submit(Req("blocker"), async _ => { entered.Open(); await release.Wait; return WorkOutcome.Ok(); });
        await entered.Wait;

        var serial = engine.Submit(Req("serial"), _ => Task.FromResult(WorkOutcome.Ok("serial")));
        Check.Equal(ExecutionStatus.Queued, engine.Get("serial")!.Status, "既定のシェルは直列");
        // 同じレーンでも、送る側が並行と言えばその命令は走る。アプリ側の制約は無い
        var parallel = await engine.SubmitAsync(Req("parallel", maxConcurrent: 2),
            _ => Task.FromResult(WorkOutcome.Ok("ran")));
        Check.Equal("ran", parallel.Stdout, "指定した命令だけ並行で走る");
        release.Open();
        await serial.Completion;
    }

    public static async Task ExclusiveGui()
    {
        var engine = new BridgeEngine();
        var uiaEntered = new Gate();
        var uiaRelease = new Gate();
        var inputEntered = new Gate();
        var inputRelease = new Gate();
        engine.Submit(Req("uia1", "uia"), async _ => { uiaEntered.Open(); await uiaRelease.Wait; return WorkOutcome.Ok(); });
        await uiaEntered.Wait;

        engine.Submit(Req("input1", "input"),
            async _ => { inputEntered.Open(); await inputRelease.Wait; return WorkOutcome.Ok(); });
        Check.Equal(ExecutionStatus.Queued, engine.Get("input1")!.Status,
            "入力は排他なので GUI が空くまで待つ");

        uiaRelease.Open();
        await inputEntered.Wait;
        engine.Submit(Req("uia2", "uia"), _ => Task.FromResult(WorkOutcome.Ok()));
        Check.Equal(ExecutionStatus.Queued, engine.Get("uia2")!.Status, "入力の最中は GUI の他を走らせない");
        var shot = await engine.SubmitAsync(Req("shot", "capture"),
            _ => Task.FromResult(WorkOutcome.Ok("ok")));
        Check.Equal("ok", shot.Stdout, "撮影は診断の目なので入力の最中でも通る");
        inputRelease.Open();
    }

    public static async Task QueueTimeoutDrops()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var release = new Gate();
        var runs = 0;
        engine.Submit(Req("blocker"), async _ => { entered.Open(); await release.Wait; return WorkOutcome.Ok(); });
        await entered.Wait;
        var stale = engine.Submit(Req("stale", queueTimeout: TimeSpan.FromMilliseconds(150)), _ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(WorkOutcome.Ok());
        });
        var result = await stale.Completion;
        Check.Equal(ExecutionStatus.QueueTimedOut, result.Status, "待機期限の最終状態");
        Check.Equal(0, runs, "古くなった命令は実行しない");
        release.Open();
    }

    public static async Task DuplicateId()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var release = new Gate();
        var runs = 0;
        var first = engine.Submit(Req("same"), async _ =>
        {
            Interlocked.Increment(ref runs);
            entered.Open();
            await release.Wait;
            return WorkOutcome.Ok("first");
        });
        await entered.Wait;
        var again = engine.Submit(Req("same"), _ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(WorkOutcome.Ok("second"));
        });
        release.Open();
        Check.Equal("first", (await again.Completion).Stdout, "再拾いは既存の実行を返す");
        await first.Completion;
        Check.Equal(1, runs, "仕事は1回だけ走る");
    }

    public static async Task NoForcedTimeout()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        var release = new Gate();
        var handle = engine.Submit(Req("long"), async ctx =>
        {
            entered.Open();
            await release.Wait;
            Check.True(!ctx.IsCancellationRequested, "勝手に取り消されない");
            return WorkOutcome.Ok("done");
        });
        await entered.Wait;
        await Task.Delay(300);
        Check.Equal(ExecutionStatus.Running, engine.Get("long")!.Status,
            "期限を指定しなければ本道は無制限");
        release.Open();
        Check.Equal("done", (await handle.Completion).Stdout, "最後まで走る");
    }

    public static async Task LogBufferBounded()
    {
        var engine = new BridgeEngine(new EngineOptions { LogBufferChars = 4096 });
        var job = engine.StartJob(new ExecutionRequest(), ctx =>
        {
            for (var i = 0; i < 2000; i++) ctx.LogLine($"line {i} {new string('a', 40)}");
            return Task.FromResult(WorkOutcome.Ok());
        });
        await job.Completion;
        var tail = engine.GetLogTail(job.Id, 100_000)!;
        Check.True(tail.Length <= 4096 + 1024, $"ログは上限の近くで止まる: {tail.Length}");
        Check.Contains("line 1999", tail, "末尾が残る");
        Check.True(!tail.Contains("line 0 "), "古い分は落ちる");
    }

    public static async Task EmergencyReportHasLogTail()
    {
        var engine = new BridgeEngine();
        var entered = new Gate();
        engine.Submit(Req("blocker"), async ctx =>
        {
            ctx.LogLine("詰まる直前の出力");
            entered.Open();
            await Task.Delay(Timeout.Infinite, ctx.Token);
            return WorkOutcome.Ok();
        });
        await entered.Wait;
        var report = await engine.EmergencyStopAsync();
        Check.Contains("詰まる直前の出力", report.LogTails["blocker"], "停止の報告だけで様子が分かる");
        Check.True(!report.RelayConfigured, "中継が未設定ならその旨が出る");
        Check.Contains("未設定", report.Summary(), "要約にも出る");
    }

    /// <summary>入れ子の子を持つ親を起こし、子孫が観測できるまで待つ</summary>
    static async Task<(Process Root, TrackedProcessTree Tree, int ChildPid)> StartTrackedTree()
    {
        var (file, arguments) = Helper.SelfCommand("tree");
        var psi = new ProcessStartInfo
        {
            FileName = file, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        var root = Process.Start(psi)!;
        var tree = new TrackedProcessTree(root, TimeSpan.FromMilliseconds(50));
        // Windows では conhost.exe が先に子として観測される。件数だけで進むと
        // conhost しか掴んでいない状態で親を落としてしまい、conhost は親と一緒に
        // 消えるので孤児が残らない（2026-12-19 実機）。親が申告した眠る子の
        // PID そのものが観測できるまで待つ
        var line = await root.StandardOutput.ReadLineAsync()
            .WaitAsync(TimeSpan.FromSeconds(10));
        Check.True(line is not null && line.StartsWith("child="), $"親が子を申告する: {line}");
        var childPid = int.Parse(line!["child=".Length..]);
        await Check.Eventually(() => tree.ObservedDescendants.Contains(childPid),
            $"実行中に眠る子 {childPid} を観測できる: [{string.Join(",", tree.ObservedDescendants)}]", seconds: 10);
        return (root, tree, childPid);
    }

    static void CleanupPids(IEnumerable<int> pids)
    {
        foreach (var pid in pids.Distinct())
            try { Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { }
    }

    public static async Task OrphanedChildReported()
    {
        // 2026-12-19 実機の形そのもの。ツリー終了が権限で例外になり本体だけ
        // 落ちると、内側が孤児で残る。ここでは親だけを落としてその状態を作り、
        // 生存確認が残った PID を出して、成功と言わないことを見る
        var (root, tree, childPid) = await StartTrackedTree();
        var children = tree.ObservedDescendants.ToArray();
        try
        {
            root.Kill(); // 本体だけ。眠る子は孤児で生き残る（conhost は親と一緒に消える）
            await root.WaitForExitAsync();
            var stop = await tree.StopAndVerifyAsync(
                TimeSpan.FromMilliseconds(300), attemptKill: false);
            Check.True(stop.RootExited, "親は落ちている");
            Check.True(!stop.FullyStopped,
                $"親の終了だけで成功と言わない: 残り=[{string.Join(",", stop.SurvivingPids)}] 子=[{string.Join(",", children)}]");
            Check.True(stop.SurvivingPids.Contains(childPid),
                $"残った子 {childPid} が PID つきで出る: [{string.Join(",", stop.SurvivingPids)}]");
            Check.Contains("孤児", stop.Note(), "読んで分かる言い方になる");
            Check.Contains(childPid.ToString(), stop.Note(), "PID が文面にも入る");
        }
        finally { CleanupPids(children.Append(root.Id)); tree.Dispose(); root.Dispose(); }
    }

    public static async Task TrackedTreeFullyStopped()
    {
        var (root, tree, _) = await StartTrackedTree();
        var children = tree.ObservedDescendants.ToArray();
        try
        {
            var stop = await tree.StopAndVerifyAsync(TimeSpan.FromSeconds(5));
            Check.True(stop.FullyStopped,
                $"全部止まった: 親終了={stop.RootExited} 残り=[{string.Join(",", stop.SurvivingPids)}] 観測=[{string.Join(",", stop.ObservedDescendants)}] 観測エラー={stop.ScanError ?? "(なし)"}");
            foreach (var child in children)
                Check.True(!Alive(child), $"子 {child} が実際に落ちている");
        }
        finally { CleanupPids(children.Append(root.Id)); tree.Dispose(); root.Dispose(); }
    }
}

/// <summary>
/// テスト用の実プロセス。シェル（/bin/bash や cmd）に頼らず、このテスト実行ファイル
/// 自身を子・孫として起こす。シェル経由だと環境ごとに「子が出力パイプを引き継ぐか」
/// が変わり、失敗したときに実装の穴なのかシェルの作法なのか切り分けられない。
/// Windows では .NET の Process.Start はリダイレクト無しだと標準ハンドルを
/// 引き継がないため、CreateProcess を直接呼び、標準ハンドルを明示して
/// 継承させる。これが「常駐を起こすシェル」が実際にやることと同じ形になる。
/// 子の寿命は30秒で、テストが失敗して片づけ漏れても自然に消える。
/// </summary>
static class Helper
{
    public const int ChildSeconds = 30;

    public static int Run(string[] args)
    {
        // args[0] は --helper
        var mode = args.Length > 1 ? args[1] : "";
        try
        {
            switch (mode)
            {
                case "sleep":
                    Thread.Sleep(TimeSpan.FromSeconds(ChildSeconds));
                    return 0;
                case "tree":
                {
                    var child = SpawnSleepingChild();
                    Console.WriteLine($"child={child}");
                    Console.Out.Flush();
                    Thread.Sleep(TimeSpan.FromSeconds(ChildSeconds)); // 親も子も居座る
                    return 0;
                }
                case "pipe-child":
                {
                    var child = SpawnSleepingChild();
                    Console.WriteLine($"child={child}");
                    Console.Out.Flush();
                    Thread.Sleep(600); // 観測の拍（50ms）が何度も回るだけ親を生かす
                    Console.WriteLine("parent-done");
                    Console.Out.Flush();
                    return 0; // 子が出力パイプを掴んだまま親だけ終わる
                }
                default:
                    Console.Error.WriteLine($"知らないヘルパーのモード: {mode}");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ヘルパーが失敗しました: {ex}");
            Console.Error.Flush();
            return 3;
        }
    }

    static int SpawnSleepingChild() =>
        OperatingSystem.IsWindows() ? SpawnWindows() : SpawnUnix();

    static int SpawnUnix()
    {
        // Unix では fd がそのまま引き継がれる
        var (file, arguments) = SelfCommand();
        var psi = new ProcessStartInfo { FileName = file, UseShellExecute = false };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        return Process.Start(psi)!.Id;
    }

    /// <summary>自分自身を起こすコマンド。dotnet 経由で動いている場合も拾う</summary>
    public static (string File, string[] Arguments) SelfCommand(params string[] extra)
    {
        var path = Environment.ProcessPath
            ?? throw new InvalidOperationException("自分の実行ファイルが分かりません");
        var name = Path.GetFileNameWithoutExtension(path);
        var args = new List<string>();
        if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            args.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        args.Add("--helper");
        args.AddRange(extra.Length == 0 ? new[] { "sleep" } : extra);
        return (path, args.ToArray());
    }

    static int SpawnWindows()
    {
        var (file, arguments) = SelfCommand();
        var commandLine = new System.Text.StringBuilder();
        commandLine.Append(Quote(file));
        foreach (var a in arguments) commandLine.Append(' ').Append(Quote(a));

        var stdin = GetStdHandle(-10);
        var stdout = GetStdHandle(-11);
        var stderr = GetStdHandle(-12);
        // .NET ランタイムが標準ハンドルを継承不可にしている場合があるので、明示して戻す
        foreach (var handle in new[] { stdin, stdout, stderr })
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                SetHandleInformation(handle, 0x1 /* HANDLE_FLAG_INHERIT */, 0x1);

        var startup = new StartupInfo
        {
            Size = (uint)Marshal.SizeOf<StartupInfo>(),
            Flags = 0x00000100, // STARTF_USESTDHANDLES
            StdInput = stdin,
            StdOutput = stdout,
            StdError = stderr,
        };
        if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero,
                inheritHandles: true, 0x08000000 /* CREATE_NO_WINDOW */,
                IntPtr.Zero, null, ref startup, out var info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                $"CreateProcess: {commandLine}");
        CloseHandle(info.Thread);
        CloseHandle(info.Process);
        return (int)info.ProcessId;
    }

    static string Quote(string value) =>
        value.Contains(' ') || value.Contains('"') || value.Length == 0
            ? "\"" + value.Replace("\"", "\\\"") + "\""
            : value;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public uint Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2;
        public IntPtr Reserved2Ptr;
        public IntPtr StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string? applicationName, System.Text.StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int stdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
}
