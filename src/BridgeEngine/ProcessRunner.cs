using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WakeMuse.BridgeEngine;

public sealed class ProcessSpec
{
    public required string FileName { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    public Encoding OutputEncoding { get; init; } = Encoding.UTF8;
    /// <summary>false は昇格実行（runas）など、リダイレクトできない場合用</summary>
    public bool RedirectOutput { get; init; } = true;
    public bool UseShellExecute { get; init; }
    public string? Verb { get; init; }
    public bool CreateNoWindow { get; init; } = true;
    /// <summary>
    /// 親が終わった後、出力パイプが閉じるのを待つ上限。子がパイプを掴んでいると
    /// ここで見切って戻る。通常は親の終了とほぼ同時に EOF が来るので、この待ちは発生しない。
    /// </summary>
    public TimeSpan OutputDrainGrace { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>パイプを掴んだ子の扱い。既定は生かしたまま戻る（常駐を起こす命令の期待動作）</summary>
    public DetachedChildPolicy ChildPolicy { get; init; } = DetachedChildPolicy.LeaveRunning;
    /// <summary>
    /// 子孫を観測する間隔。親が終わると親子関係が辿れなくなる環境があるので、
    /// 生きている間に記録する。これは開始直後（最初の数秒）の間隔で、
    /// その後は1秒まで広げる（DescendantTracker.ScanLoopAsync）。
    /// 1秒より大きい値を渡せば、ずっとその間隔のままになる
    /// </summary>
    public TimeSpan DescendantScanInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public int OutputBufferChars { get; init; } = 256 * 1024;
    public Action<int>? OnStarted { get; init; }
}

public sealed record ProcessRunResult
{
    public required int ExitCode { get; init; }
    public required string Stdout { get; init; }
    public required string Stderr { get; init; }
    public required bool WasCancelled { get; init; }
    /// <summary>親は終わったのに出力パイプが閉じなかった。子が掴んでいる</summary>
    public required bool OutputPipeHeldByDescendant { get; init; }
    /// <summary>実行中に観測した子孫の PID</summary>
    public IReadOnlyList<int> DescendantPids { get; init; } = Array.Empty<int>();
    public IReadOnlyList<int> DescendantsKilled { get; init; } = Array.Empty<int>();
    /// <summary>打ち切り後も生きていた子孫。親が落ちただけでは成功と言わないための生存確認</summary>
    public IReadOnlyList<int> SurvivingDescendants { get; init; } = Array.Empty<int>();
    /// <summary>起動した親プロセスの PID</summary>
    public int ProcessId { get; init; }
    /// <summary>子孫の観測で最後に起きた例外。観測できなかった理由を握り潰さない</summary>
    public string? DescendantScanError { get; init; }
    /// <summary>子孫を観測した回数</summary>
    public int DescendantScans { get; init; }
    public bool StdoutTruncated { get; init; }
    public bool StderrTruncated { get; init; }
    public required TimeSpan Duration { get; init; }

    public WorkOutcome ToWorkOutcome() => new()
    {
        ExitCode = ExitCode,
        Stdout = Stdout,
        Stderr = Stderr,
        WasCancelled = WasCancelled,
    };

    /// <summary>中継へ添えられる一言。子が残っているなら、そのことが読んで分かるように</summary>
    public string Note() =>
        !OutputPipeHeldByDescendant ? ""
        : DescendantsKilled.Count > 0
            ? $"出力パイプを掴んでいた子プロセス（{string.Join(", ", DescendantsKilled)}）を終了して回収しました"
            : $"親プロセスは終了しましたが、出力パイプを掴んだ子プロセスが残っています"
              + (DescendantPids.Count > 0 ? $"（観測した PID: {string.Join(", ", DescendantPids)}）" : "")
              + "。子はそのまま生かしてあります";
}

/// <summary>
/// 出力読み取りで詰まらないプロセス実行。
///
/// 詰まりの正体は、親が終わっても子の出力ハンドルが開いている限り
/// ReadToEnd が EOF を返さないこと。常駐（PocketBase 等）を起こすシェルで
/// キュー全体が止まったのはこれだった。ここでは出力を別タスクで吸い続け、
/// 親の終了を正として扱い、パイプが閉じる待ちには上限を付ける。
/// 上限を過ぎたら「子が掴んでいる」と判定し、指定された方針で子を扱って戻る。
/// 既定では子を生かす。常駐を起こしたくて送った命令で常駐を殺しては本末転倒だからで、
/// 残っている事実と PID は結果に出す。殺したい場合は送る側が指定する。
/// </summary>
public static class ProcessRunner
{
    public static async Task<ProcessRunResult> RunAsync(WorkContext context, ProcessSpec spec)
    {
        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            UseShellExecute = spec.UseShellExecute,
            CreateNoWindow = spec.CreateNoWindow,
            RedirectStandardOutput = spec.RedirectOutput && !spec.UseShellExecute,
            RedirectStandardError = spec.RedirectOutput && !spec.UseShellExecute,
        };
        foreach (var arg in spec.Arguments) psi.ArgumentList.Add(arg);
        if (!string.IsNullOrWhiteSpace(spec.WorkingDirectory) && Directory.Exists(spec.WorkingDirectory))
            psi.WorkingDirectory = spec.WorkingDirectory;
        if (spec.Environment is not null)
            foreach (var (k, v) in spec.Environment) psi.Environment[k] = v;
        if (spec.Verb is not null) psi.Verb = spec.Verb;
        if (psi.RedirectStandardOutput)
        {
            psi.StandardOutputEncoding = spec.OutputEncoding;
            psi.StandardErrorEncoding = spec.OutputEncoding;
        }

        var stdout = new LogBuffer(spec.OutputBufferChars);
        var stderr = new LogBuffer(spec.OutputBufferChars);
        var started = Stopwatch.StartNew();
        var process = new Process { StartInfo = psi };
        process.Start();
        var pid = process.Id;
        context.NoteProcessId(pid);
        spec.OnStarted?.Invoke(pid);

        var tracker = new DescendantTracker(pid);
        // 取り消しではツリーごと落とす。親が既に終わっていてツリーが辿れない場合に備え、
        // 観測済みの子孫も併せて落とす
        using var stopRegistration = context.RegisterStopAction(() =>
        {
            // 落とす直前にもう一度観測する。定常の観測は開始直後を過ぎると
            // 1秒間隔まで広げてあるので、打ち切りの瞬間に生きているツリーは
            // ここで確実に控える（TrackedProcessTree.BeginStop と同じ形）
            tracker.Scan();
            ProcessTree.TryKill(process);
            tracker.KillAll();
        });

        using var pumpCts = new CancellationTokenSource();
        var pumps = new List<Task>();
        if (psi.RedirectStandardOutput)
        {
            pumps.Add(PumpAsync(process.StandardOutput, stdout, context, pumpCts.Token));
            pumps.Add(PumpAsync(process.StandardError, stderr, context, pumpCts.Token));
        }

        using var scanCts = new CancellationTokenSource();
        var scanning = spec.DescendantScanInterval > TimeSpan.Zero
            ? tracker.ScanLoopAsync(spec.DescendantScanInterval, scanCts.Token)
            : Task.CompletedTask;

        // 親の終了が正。取り消し時は上の後始末がプロセスを落とすので、ここは自然に戻る
        await process.WaitForExitAsync().ConfigureAwait(false);
        tracker.Scan(); // Windows では親が死んでも親 PID が残るので、最後にもう一度見る
        scanCts.Cancel();
        try { await scanning.ConfigureAwait(false); } catch { }

        var pipeHeld = false;
        IReadOnlyList<int> killed = Array.Empty<int>();
        if (pumps.Count > 0)
        {
            var all = Task.WhenAll(pumps);
            if (spec.ChildPolicy == DetachedChildPolicy.WaitForOutput
                && !context.IsCancellationRequested)
            {
                // 送る側が明示した「閉じるまで待つ」。ただし取り消しでは子孫を落として戻る
                using var registration = context.Token.Register(() => tracker.KillAll());
                await all.ConfigureAwait(false);
            }
            else
            {
                var drained = await Task.WhenAny(all, Task.Delay(spec.OutputDrainGrace))
                    .ConfigureAwait(false) == all;
                pipeHeld = !drained;
                if (pipeHeld && spec.ChildPolicy == DetachedChildPolicy.KillDescendants)
                {
                    killed = tracker.KillAll();
                    // 子を落とせばパイプが閉じるはずだが、ここも無制限には待たない
                    await Task.WhenAny(all, Task.Delay(spec.OutputDrainGrace)).ConfigureAwait(false);
                }
            }
            if (!all.IsCompleted)
            {
                // 読み取りタスクは見捨てる。取り消しを試し、例外は吸っておく
                pumpCts.Cancel();
                _ = all.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
        }

        var wasCancelled = context.IsCancellationRequested;
        IReadOnlyList<int> surviving = Array.Empty<int>();
        if (wasCancelled)
        {
            // 親の終了で成功にしない。観測済み子孫の生存を確認し、短い猶予の
            // 間は個別終了も繰り返す。残れば PID を結果に出す
            var limit = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (true)
            {
                surviving = tracker.AlivePids();
                if (surviving.Count == 0 || DateTime.UtcNow >= limit) break;
                tracker.KillAll();
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
        int exitCode;
        try { exitCode = wasCancelled ? -1 : process.ExitCode; }
        catch { exitCode = -1; }
        var result = new ProcessRunResult
        {
            ExitCode = exitCode,
            Stdout = stdout.All(),
            Stderr = stderr.All(),
            WasCancelled = wasCancelled,
            OutputPipeHeldByDescendant = pipeHeld,
            DescendantPids = tracker.Pids,
            DescendantsKilled = killed,
            SurvivingDescendants = surviving,
            ProcessId = pid,
            DescendantScanError = tracker.LastScanError,
            DescendantScans = tracker.Scans,
            StdoutTruncated = stdout.Truncated,
            StderrTruncated = stderr.Truncated,
            Duration = started.Elapsed,
        };
        if (pipeHeld) context.LogLine("[プロセス] " + result.Note());
        // パイプを掴んだ子がいる間は Process を破棄しない（見捨てた読み取りが掴んでいる）。
        // 参照が落ちれば GC が後始末する
        if (!pipeHeld) process.Dispose();
        return result;
    }

    static async Task PumpAsync(StreamReader reader, LogBuffer buffer,
        WorkContext context, CancellationToken token)
    {
        var chars = new char[4096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(chars.AsMemory(), token).ConfigureAwait(false);
                if (read == 0) return;
                var text = new string(chars, 0, read);
                buffer.Append(text);
                context.Log.Append(text); // ジョブのログ末尾で途中経過が見えるように
            }
        }
        catch { /* パイプの後始末や取り消しで終わるのは正常 */ }
    }
}

public sealed record ProcessTreeStopResult
{
    public required int RootPid { get; init; }
    public required bool RootExited { get; init; }
    public required IReadOnlyList<int> ObservedDescendants { get; init; }
    /// <summary>打ち切り後も生きていた PID（親を含む）。空のときだけ「全部止まった」と言える</summary>
    public required IReadOnlyList<int> SurvivingPids { get; init; }
    public string? ScanError { get; init; }
    public bool FullyStopped => RootExited && SurvivingPids.Count == 0;

    public string Note() => FullyStopped
        ? ObservedDescendants.Count > 0
            ? $"プロセスツリーごと終了しました（親 PID {RootPid}、観測した子孫 {string.Join(", ", ObservedDescendants)} も生存確認済み）"
            : $"プロセスを終了しました（PID {RootPid}、子孫は観測されませんでした）"
        : $"ただし PID {string.Join(", ", SurvivingPids)} がそのまま動いています"
          + (RootExited ? "（親は落ちましたが、子が孤児で残りました）" : "")
          + "。未昇格のアプリからは昇格プロセスを終了させられず、アプリの再起動でも消えません"
          + (ScanError is null ? "" : $"。子孫の観測エラー: {ScanError}");
}

/// <summary>
/// エンジン外で起動したプロセス（昇格実行の runas 等）の子孫を、実行中から
/// 観測し、打ち切り後に「本当に全部落ちたか」を生存確認で決める。
///
/// 親の終了だけで成功と言わないのが要点。呼び出し側が二重に包むと
/// PowerShell が入れ子になり、ツリー終了が権限で例外→本体だけ落ちる、という
/// 形で内側が孤児で残る（2026-12-19 実機）。親が死んでからでは親子関係が
/// 辿れない環境もあるので、観測は生きている間に定期的に行う。
/// </summary>
public sealed class TrackedProcessTree : IDisposable
{
    readonly Process _root;
    readonly DescendantTracker _tracker;
    readonly CancellationTokenSource _scanCts = new();
    readonly Task _scanning;
    int _stopAttempts;

    public TrackedProcessTree(Process root, TimeSpan? scanInterval = null)
    {
        _root = root;
        _tracker = new DescendantTracker(root.Id);
        _tracker.Scan();
        _scanning = _tracker.ScanLoopAsync(scanInterval ?? TimeSpan.FromMilliseconds(100), _scanCts.Token);
    }

    public int RootPid => _root.Id;
    public IReadOnlyList<int> ObservedDescendants => _tracker.Pids;

    /// <summary>
    /// 終了を試す。ツリーごとを試し、通らなくても観測済みの子孫を個別に試す。
    /// 戻り値は持たない。成否は StopAndVerifyAsync の生存確認だけで決める。
    /// </summary>
    public void BeginStop()
    {
        Interlocked.Increment(ref _stopAttempts);
        _tracker.Scan();
        ProcessTree.TryKill(_root);
        _tracker.KillAll();
        try { if (!_root.HasExited) _root.Kill(); } catch { }
    }

    /// <summary>
    /// 終了を試してから猶予の間、親と観測済み子孫の生存を繰り返し確認する。
    /// attemptKill=false はテスト用で、「親だけ落ちて子が残った」形を
    /// そのまま報告できるかを見るためにある。
    /// </summary>
    public async Task<ProcessTreeStopResult> StopAndVerifyAsync(
        TimeSpan grace, bool attemptKill = true)
    {
        _tracker.Scan();
        if (attemptKill) BeginStop();
        var limit = DateTime.UtcNow + grace;
        while (true)
        {
            var surviving = Surviving();
            if (surviving.Count == 0 || DateTime.UtcNow >= limit)
            {
                return new ProcessTreeStopResult
                {
                    RootPid = RootPid,
                    RootExited = RootExited(),
                    ObservedDescendants = _tracker.Pids,
                    SurvivingPids = surviving,
                    ScanError = _tracker.LastScanError,
                };
            }
            await Task.Delay(50).ConfigureAwait(false);
            // 猶予の途中で新しく見えた子孫も落としに行く。1回きりだと、
            // 打ち切りの直前に生まれた子が観測と終了の隙間に残る
            _tracker.Scan();
            if (attemptKill) _tracker.KillAll();
        }
    }

    bool RootExited()
    {
        try { return _root.HasExited; } catch { return !ProcessTree.IsAlive(RootPid, null); }
    }

    IReadOnlyList<int> Surviving()
    {
        var alive = _tracker.AlivePids().ToList();
        if (!RootExited() && !alive.Contains(RootPid)) alive.Insert(0, RootPid);
        return alive;
    }

    public void Dispose()
    {
        _scanCts.Cancel();
        _ = _scanning.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        _scanCts.Dispose();
    }
}

/// <summary>
/// 子孫プロセスの観測。Linux では親が死ぬと子が init へ付け替わり親子関係が消えるため、
/// 親が生きている間に定期的に記録する。Windows は Toolhelp スナップショットで辿る。
/// PID の再利用で無関係なプロセスを落とさないよう、開始時刻も併せて覚える。
/// </summary>
internal sealed class DescendantTracker(int rootPid)
{
    readonly object _lock = new();
    readonly Dictionary<int, DateTime?> _seen = new();
    string? _lastScanError;
    int _scans;

    public IReadOnlyList<int> Pids { get { lock (_lock) return _seen.Keys.ToArray(); } }
    public string? LastScanError { get { lock (_lock) return _lastScanError; } }
    public int Scans { get { lock (_lock) return _scans; } }

    /// <summary>開始直後に細かく見る長さ。シェルが子や常駐を起こすのはたいていここに収まる</summary>
    static readonly TimeSpan DenseScanWindow = TimeSpan.FromSeconds(5);
    /// <summary>それ以降の間隔。送る側がこれより大きい間隔を指定していたら、そちらを尊重する</summary>
    static readonly TimeSpan RelaxedScanInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 観測のループ。1回が全プロセスのスナップショットなので、100ms の
    /// まま回すとジョブ1本につき毎秒10回、並行した分だけ掛け算になる。
    /// 開始直後の数秒だけ指定の間隔で細かく見て、その後は1秒へ広げる。
    ///
    /// 広げて増える危険は、「中間のプロセスが孫を起こしてすぐ死に、
    /// 生き残った孫だけが残る」形だけだ。辿るのは生きている親子関係なので、
    /// 孫が生まれてから中間が死ぬまでの間に観測が1回入れば辿れるが、
    /// その窓を踏み外せる長さが100msから1秒へ伸びる（中間そのものを
    /// 前に観測済みでも、それだけでは死んだ中間の先へは辿れない）。
    /// 短命な子そのものは、死んでいる以上は報告の PID 一覧が薄くなるだけで
    /// 害は無い。生き残っている分については、親の終了直後の最後の観測
    /// （Windows は親 PID が残る）、打ち切り直前の観測、ツリーごと終了が
    /// その瞬間の生きているツリーを改めて見るので、取り逃がすのは
    /// 「孫を起こしてから1秒未満で中間が消えて、根から親子関係で
    /// 辿れなくなった孫」に限られる。
    /// Job Object へ入れれば観測自体が要らなくなるが、昇格実行や
    /// 「子を生かして戻る」方針との兼ね合いがあるので、今回は間隔だけ直す。
    /// </summary>
    public async Task ScanLoopAsync(TimeSpan interval, CancellationToken token)
    {
        var relaxed = interval > RelaxedScanInterval ? interval : RelaxedScanInterval;
        var started = Stopwatch.StartNew();
        while (!token.IsCancellationRequested)
        {
            Scan();
            var delay = started.Elapsed < DenseScanWindow ? interval : relaxed;
            try { await Task.Delay(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void Scan()
    {
        List<(int Pid, int Parent)> all;
        try { all = OperatingSystem.IsWindows() ? WindowsProcesses() : ProcProcesses(); }
        catch (Exception ex)
        {
            // 観測できない理由は結果に出す。握り潰すと「子がいない」と区別が付かない
            lock (_lock) _lastScanError = $"{ex.GetType().Name}: {ex.Message}";
            return;
        }
        lock (_lock) { _scans++; _lastScanError = null; }
        var children = all.GroupBy(p => p.Parent)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Pid).ToList());
        var frontier = new Queue<int>();
        frontier.Enqueue(rootPid);
        var visited = new HashSet<int> { rootPid };
        while (frontier.Count > 0)
        {
            var parent = frontier.Dequeue();
            if (!children.TryGetValue(parent, out var kids)) continue;
            foreach (var kid in kids)
            {
                if (!visited.Add(kid)) continue;
                frontier.Enqueue(kid);
                lock (_lock)
                {
                    if (_seen.ContainsKey(kid)) continue;
                    DateTime? start = null;
                    try
                    {
                        using var p = Process.GetProcessById(kid);
                        start = p.StartTime.ToUniversalTime();
                    }
                    catch { }
                    _seen[kid] = start;
                }
            }
        }
    }

    public IReadOnlyList<int> KillAll()
    {
        KeyValuePair<int, DateTime?>[] targets;
        lock (_lock) targets = _seen.ToArray();
        var killed = new List<int>();
        foreach (var (pid, start) in targets)
            if (ProcessTree.TryKillById(pid, start)) killed.Add(pid);
        return killed;
    }

    /// <summary>観測した子孫のうち、今も生きている PID。PID 再利用は開始時刻で除く</summary>
    public IReadOnlyList<int> AlivePids()
    {
        KeyValuePair<int, DateTime?>[] seen;
        lock (_lock) seen = _seen.ToArray();
        return seen.Where(kv => ProcessTree.IsAlive(kv.Key, kv.Value))
                   .Select(kv => kv.Key).ToArray();
    }

    static List<(int, int)> ProcProcesses()
    {
        var result = new List<(int, int)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            string stat;
            try { stat = File.ReadAllText(Path.Combine(dir, "stat")); }
            catch { continue; }
            // comm は括弧内に空白を含み得るので、最後の ')' から後ろを読む
            var close = stat.LastIndexOf(')');
            if (close < 0) continue;
            var fields = stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 1 && int.TryParse(fields[1], out var parent))
                result.Add((pid, parent));
        }
        return result;
    }

    static List<(int, int)> WindowsProcesses()
    {
        var result = new List<(int, int)>();
        var snapshot = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                "CreateToolhelp32Snapshot");
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                    $"Process32First (dwSize={entry.Size})");
            do { result.Add(((int)entry.ProcessId, (int)entry.ParentProcessId)); }
            while (Process32Next(snapshot, ref entry));
            return result;
        }
        finally { CloseHandle(snapshot); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
}
