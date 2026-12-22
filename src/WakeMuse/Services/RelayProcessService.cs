using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using WakeMuse.Core;

namespace WakeMuse.Services;

/// <summary>
/// 中継（PocketBase）とFunnelの公開を、このアプリの寿命に合わせる。
///
/// PCを常時つけていない人が普通なので、サービスの登録やタスクスケジューラの
/// 設定を利用者にさせない。アプリが起動したら中継も起動し、アプリを終了したら
/// 一緒に落とす。ただし落とすのは自分が起こした分だけで、既に動いていた
/// PocketBaseや、自分で公開したのではないFunnelには触らない。
///
/// Funnelの有効化そのものは tailscaled が持つ永続設定で、プロセスの寿命では
/// ない（--bg で付けると再起動後も戻ってくる）。だから寿命を合わせるには、
/// 起動時に付け、終了時に自分の経路だけを off する必要がある。アプリが
/// 落ちて閉じ損ねた場合に備えて「自分が公開した」という印をファイルに残し、
/// 次の起動でその公開を引き取って、終了時にきちんと閉じる。
///
/// 公開するのは /api だけ（--set-path）。管理画面（/_/）はインターネットに
/// 出さない。アプリ自身は 127.0.0.1 へ直接つなぐので、Funnelが駄目でも
/// ローカルの中継は動く。
/// </summary>
public sealed class RelayProcessService : IDisposable
{
    readonly SettingsStore _store;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly IUiThread _ui;
    readonly IUiTimer _timer;
    readonly SemaphoreSlim _gate = new(1, 1);
    Process? _pocketBase;          // 自分が起こした分だけが入る
    IntPtr _job = IntPtr.Zero;     // アプリが落ちても子が残らないようにする
    bool _externalPocketBase;      // 既に動いていた（落とさない）
    bool _funnelOwned;             // 自分が公開した（終了時に閉じる）
    bool _funnelExternal;          // 既に公開されていた（触らない）
    bool _stopping;
    int _restartAttempt;
    int _unresponsiveChecks;
    DateTime _nextStartAt = DateTime.MinValue;
    DateTime _nextFunnelAt = DateTime.MinValue;
    DateTime _healthySince = DateTime.MinValue;

    public string StatusText { get; private set; } = "";
    /// <summary>ホームの下のバーに出す分。正常なときと未設定のときは空。</summary>
    public string ProblemText { get; private set; } = "";
    public string FunnelUrl { get; private set; } = "";
    public event Action? Updated;

    AppSettings S => _store.Settings;
    static string MarkerFile => Path.Combine(AppPaths.Root, "relay-owned.json");
    static string PocketBaseLog => Path.Combine(AppPaths.Root, "pocketbase.log");

    public RelayProcessService(SettingsStore store, IUiThread ui)
    {
        _store = store; _ui = ui;
        // 見張りの入口で裏へ移す。画面のタイマーから素直に始めると、
        // ドライブの確認、Process.Start、KillPocketBase の WaitForExit(5000)
        // まで通信の続きとして UI スレッドで走る。画面へ触るのは状態の
        // 通知だけで、購読側が BeginInvoke で受けている
        _timer = ui.CreateTimer(TimeSpan.FromSeconds(5), () => _ = Task.Run(TickAsync));
    }

    // タイマーは画面のスレッドの持ち物なので、入り切りだけはそちらへ
    // 投げる。見張りも終了も裏で回るようになったぶん、ここを通さないと
    // 別のスレッドからタイマーを触ることになる。投げた順に
    // 実行されるので、止めてから起こす順序はそのまま残る
    void StartTimer() => OnTimerThread(() => _timer.Start());
    void StopTimer() => OnTimerThread(() => _timer.Stop());
    void OnTimerThread(Action action)
    {
        if (_ui.IsCurrent) action();
        else _ui.Post(action);
    }

    /// <summary>面倒を見る対象があるか。中継がローカルで、exeの場所が分かっているときだけ。</summary>
    // セッションが閉じていれば中継ごと止める（通話だけの状態）。
    // PC操作の保存値はセッションの開閉と連動する鏡なので、ここは
    // 今までどおり PcOn を見ればよい。自分が起こした分だけを落とす
    // 約束はそのままで、外で動いていた PocketBase は落とさないが、
    // ブリッジも非常用も読まなくなる。
    public bool Applicable => S.PcOn && S.ManageRelayWithApp
        && RelayLogic.LocalPort(S.BridgeUrl) is not null
        && !string.IsNullOrWhiteSpace(S.PocketBaseExePath);

    public void Start()
    {
        if (!Applicable)
        {
            SetStatus(!S.PcOn ? "セッションが閉じています" : S.ManageRelayWithApp ? "" : "中継はアプリと一緒に起動しません（設定）", "");
            return;
        }
        StartTimer();
        _ = Task.Run(TickAsync);
    }

    /// <summary>
    /// 設定が変わったときに呼ぶ。オフにされたら、自分が起こした分を
    /// その場で落とす。画面側から待たれるが、中身は裏で回す。Funnel の
    /// 停止や WaitForExit の続きを UI スレッドへ戻さないためで、
    /// 呼び出し側の続き（表示の更新）は呼び出し側の文脈へ戻る
    /// </summary>
    public Task ReconfigureAsync() => Task.Run(ReconfigureCoreAsync);

    async Task ReconfigureCoreAsync()
    {
        if (!Applicable) { StopTimer(); await StopOwnedAsync("設定でオフになりました"); Start(); return; }
        if (!S.ManageFunnelWithApp && _funnelOwned) await StopFunnelAsync("設定でオフになりました");
        StartTimer();   // 既に回っていれば何もしない
        await TickAsync();
    }

    void SetStatus(string status, string problem)
    {
        if (StatusText == status && ProblemText == problem) return;
        StatusText = status; ProblemText = problem;
        Log.Write("relay " + (problem.Length > 0 ? problem : status));
        Updated?.Invoke();
    }

    async Task TickAsync()
    {
        if (_stopping || !await _gate.WaitAsync(0)) return;
        try { await TickCoreAsync(); }
        catch (Exception ex) { Log.Write("relay tick: " + ex.Message); }
        finally { _gate.Release(); }
    }

    async Task TickCoreAsync()
    {
        if (!Applicable || RelayLogic.LocalPort(S.BridgeUrl) is not { } port) return;
        var exe = S.PocketBaseExePath.Trim();
        if (!File.Exists(exe))
        {
            SetStatus("中継を起動できません", $"PocketBase が見つかりません（{exe}）。導入手順書をMuseに読ませてください");
            return;
        }

        if (await HealthyAsync(port))
        {
            _unresponsiveChecks = 0;
            if (_healthySince == DateTime.MinValue) _healthySince = DateTime.UtcNow;
            if (DateTime.UtcNow - _healthySince > TimeSpan.FromMinutes(1)) _restartAttempt = 0;
            if (_pocketBase is null && !_externalPocketBase)
            {
                // 自分が起こしていないのに応答する＝既に動いていた。二重に起こさず、落としもしない。
                _externalPocketBase = true;
                Log.Write($"relay pocketbase already running on 127.0.0.1:{port} (not ours, will not stop it)");
            }
            await EnsureFunnelAsync(port);
            var who = _externalPocketBase ? "既に動いていたものを使っています" : "アプリと一緒に起動しています";
            SetStatus(_funnelOwned || _funnelExternal
                ? $"中継は動いています（{who}）。公開先 {FunnelUrl}"
                : $"中継は動いています（{who}）{FunnelNote()}", FunnelProblem());
            return;
        }

        _healthySince = DateTime.MinValue;

        // 応答が無い。自分が起こしたプロセスが生きているなら、数回待ってから入れ替える。
        if (_pocketBase is { HasExited: false })
        {
            if (++_unresponsiveChecks < 3)
            {
                SetStatus("中継の応答を待っています", "中継（PocketBase）が応答しません。様子を見ています");
                return;
            }
            Log.Write("relay pocketbase unresponsive for 3 checks, restarting ours");
            KillPocketBase();
            _unresponsiveChecks = 0;
            ScheduleRestart("応答が無かったため");
            return;
        }
        if (_pocketBase is { HasExited: true } dead)
        {
            Log.Write($"relay pocketbase exited code={SafeExitCode(dead)}");
            _pocketBase.Dispose(); _pocketBase = null;
            ScheduleRestart("中継が落ちたため");
        }
        if (_externalPocketBase)
        {
            // 既に動いていた分が消えた（管理者モードの再起動で前のアプリが落とした場合など）。
            // ここで引き取って、自分の分として起こし直す。
            _externalPocketBase = false;
            Log.Write("relay the pocketbase that was already running is gone, taking over");
        }
        if (await PortBusyAsync(port))
        {
            // 誰かがポートを握っているのにPocketBaseとして応答しない。相手は殺さない。
            SetStatus("中継を起動できません",
                $"ポート {port} は使用中ですが、PocketBaseとして応答しません。別のプログラムが使っている可能性があります");
            return;
        }
        if (DateTime.UtcNow < _nextStartAt)
        {
            SetStatus("中継を起こし直します",
                $"中継（PocketBase）が止まっています。{Math.Ceiling((_nextStartAt - DateTime.UtcNow).TotalSeconds)}秒後に起こし直します");
            return;
        }
        StartPocketBase(exe, port);
    }

    void ScheduleRestart(string why)
    {
        _restartAttempt++;
        var delay = RelayLogic.RestartDelay(_restartAttempt);
        _nextStartAt = DateTime.UtcNow + delay;
        SetStatus("中継を起こし直します",
            $"中継（PocketBase）が止まっています（{why}）。{delay.TotalSeconds:0}秒後に起こし直します");
    }

    string _funnelProblem = "";
    string FunnelProblem() => _funnelProblem;
    string FunnelNote() => S.ManageFunnelWithApp ? "" : "。Funnelの公開はアプリと合わせません（設定）";

    void StartPocketBase(string exe, int port)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(exe))!;
            var psi = new ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = dir,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("serve");
            // 127.0.0.1 にだけ bind する。外へ出すのはFunnelの仕事。
            psi.ArgumentList.Add($"--http=127.0.0.1:{port}");
            psi.ArgumentList.Add("--dir");
            psi.ArgumentList.Add(Path.Combine(dir, "pb_data"));
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => AppendPbLog(e.Data);
            p.ErrorDataReceived += (_, e) => AppendPbLog(e.Data);
            p.Start();
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            AssignToJob(p);
            _pocketBase = p;
            _externalPocketBase = false;
            Log.Write($"relay pocketbase started pid={p.Id} 127.0.0.1:{port}");
            SetStatus("中継を起動しています", "");
        }
        catch (Exception ex)
        {
            Log.Write("relay pocketbase start failed: " + ex.Message);
            ScheduleRestart("起動に失敗したため");
        }
    }

    static readonly object PbLogLock = new();
    static DateTime _pbLogHousekeepingUtc = DateTime.MinValue;
    static void AppendPbLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try
        {
            lock (PbLogLock)
            {
                // 置き場の確認と大きさの確認は間引く。PocketBase の出力は
                // 要求のたびに来るので、1行ごとに両方やる理由が無い。
                // 追記そのものは毎回で、開いたままのストリームは持たない
                // （終了や落ちた回に、書きかけを抱えたままにしないため）
                if (DateTime.UtcNow >= _pbLogHousekeepingUtc)
                {
                    _pbLogHousekeepingUtc = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                    Directory.CreateDirectory(AppPaths.Root);
                    if (File.Exists(PocketBaseLog) && new FileInfo(PocketBaseLog).Length > 1_000_000)
                        File.Move(PocketBaseLog, PocketBaseLog + ".1", overwrite: true);
                }
                File.AppendAllText(PocketBaseLog, line + Environment.NewLine);
            }
        }
        catch { _pbLogHousekeepingUtc = DateTime.MinValue; }   // 次の1行で置き場から作り直す
    }

    async Task<bool> HealthyAsync(int port)
    {
        try
        {
            using var res = await _http.GetAsync($"http://127.0.0.1:{port}/api/health");
            return res.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    static async Task<bool> PortBusyAsync(int port)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await c.ConnectAsync("127.0.0.1", port, cts.Token);
            return true;
        }
        catch { return false; }
    }

    // ── Funnel ──
    async Task EnsureFunnelAsync(int port)
    {
        if (!S.ManageFunnelWithApp || _funnelOwned || _funnelExternal) return;
        if (DateTime.UtcNow < _nextFunnelAt) return;
        var ts = FindTailscale();
        if (ts is null)
        {
            _funnelProblem = "Tailscale が見つからないため、外からは届きません（ローカルの中継は動いています）";
            _nextFunnelAt = DateTime.UtcNow.AddMinutes(1);
            return;
        }
        var https = RelayLogic.IsValidFunnelPort(S.FunnelHttpsPort) ? S.FunnelHttpsPort : 443;
        var (statusCode, statusOut) = await RunAsync(ts, new[] { "funnel", "status" }, 15);
        if (statusCode == 0 && RelayLogic.FunnelStatusHasOurRoute(statusOut, port))
        {
            FunnelUrl = RelayLogic.ExtractFunnelUrl(statusOut) ?? S.FunnelUrl;
            if (File.Exists(MarkerFile))
            {
                // 前の自分が公開して、落ちて閉じ損ねた分。引き取って終了時に閉じる。
                _funnelOwned = true;
                Log.Write($"relay funnel already public at {FunnelUrl}, marker says it was ours - adopting");
            }
            else
            {
                _funnelExternal = true;
                Log.Write($"relay funnel already public at {FunnelUrl} (not ours, will not turn it off)");
            }
            RememberFunnelUrl();
            _funnelProblem = "";
            return;
        }
        // /api だけを出す。管理画面は出さない。
        var (code, output) = await RunAsync(ts, new[]
        {
            "funnel", "--bg", "--yes", $"--https={https}",
            $"--set-path={RelayLogic.FunnelPath}", $"http://127.0.0.1:{port}{RelayLogic.FunnelPath}",
        }, 60);
        if (code != 0)
        {
            var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? "理由不明";
            _funnelProblem = $"Funnelで公開できませんでした: {first}（ローカルの中継は動いています）";
            Log.Write($"relay funnel enable failed code={code}: {output.Trim()}");
            _nextFunnelAt = DateTime.UtcNow.AddMinutes(1);
            return;
        }
        _funnelOwned = true;
        FunnelUrl = RelayLogic.ExtractFunnelUrl(output) ?? "";
        if (FunnelUrl.Length == 0)
        {
            var (_, again) = await RunAsync(ts, new[] { "funnel", "status" }, 15);
            FunnelUrl = RelayLogic.ExtractFunnelUrl(again) ?? S.FunnelUrl;
        }
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(MarkerFile,
                $"{{\"https\":{https},\"path\":\"{RelayLogic.FunnelPath}\",\"localPort\":{port},"
                + $"\"url\":\"{FunnelUrl}\",\"startedAtUtc\":\"{DateTime.UtcNow:u}\"}}");
        }
        catch { }
        RememberFunnelUrl();
        _funnelProblem = "";
        Log.Write($"relay funnel public {FunnelUrl}{RelayLogic.FunnelPath} -> 127.0.0.1:{port} (admin UI stays local)");
    }

    void RememberFunnelUrl()
    {
        if (FunnelUrl.Length > 0 && S.FunnelUrl != FunnelUrl)
        { S.FunnelUrl = FunnelUrl; _store.Save(notify: false); }
    }

    string? _tailscaleExe;          // 探し当てた場所。起動に失敗した回だけ忘れる

    string? FindTailscale()
    {
        // 設定で名指しされた分は毎回そちらを見る（確認は1件だけで安い）。
        // 探す方は全ドライブと PATH の確認になるので、見つけた場所を
        // プロセスの間覚えておく。消された・移された回は起動が失敗し、
        // RunAsync がそこで忘れるので、次の回に探し直す
        if (!string.IsNullOrWhiteSpace(S.TailscaleExePath) && File.Exists(S.TailscaleExePath.Trim()))
            return S.TailscaleExePath.Trim();
        if (_tailscaleExe is not null) return _tailscaleExe;
        var candidates = new List<string>();
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (root.Length > 0) candidates.Add(Path.Combine(root, "Tailscale", "tailscale.exe"));
        // C: 以外に入れている人がいる（D: など別のドライブの例がある）。
        try
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                candidates.Add(Path.Combine(d.RootDirectory.FullName, "Program Files", "Tailscale", "tailscale.exe"));
        }
        catch { }
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            if (p.Trim().Length > 0) candidates.Add(Path.Combine(p.Trim(), "tailscale.exe"));
        return _tailscaleExe = candidates.FirstOrDefault(File.Exists);
    }

    async Task<(int Code, string Output)> RunAsync(string exe, string[] args, int timeoutSeconds)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = new Process { StartInfo = psi };
            p.Start();
            var so = p.StandardOutput.ReadToEndAsync();
            var se = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (-1, $"tailscale が {timeoutSeconds}秒で返りませんでした");
            }
            return (p.ExitCode, (await Safe(so)) + "\n" + (await Safe(se)));
        }
        catch (Exception ex)
        {
            // 起動そのものが通らなかった回だけ、覚えた場所を忘れる。
            // 期限切れや 0 でない終了コードは「場所は合っていて中身が
            // 転んだ」ので、探し直しても同じ場所へ戻るだけになる
            if (string.Equals(exe, _tailscaleExe, StringComparison.OrdinalIgnoreCase))
                _tailscaleExe = null;
            return (-1, ex.Message);
        }
    }
    // 起動したプロセスが終わっても、その子（常駐サーバーなど）が出力パイプを
    // 掴んだままのことがある。ReadToEnd を素直に待つと、ブリッジ全体が
    // 二度と次のコマンドを取れなくなる（2026-12-18 実機で踏んだ）。
    // だから出力の回収には必ず期限を付ける。
    static async Task<string> Safe(Task<string> t)
    {
        try
        {
            var done = await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(3)));
            return done == t ? await t : "";
        }
        catch { return ""; }
    }

    // ── 終了 ──
    /// <summary>
    /// アプリの終了時に呼ぶ。自分が公開したFunnelだけを閉じ、自分が起こした
    /// PocketBaseだけを落とす。reset は使わない（他の公開まで消えるため）。
    /// </summary>
    public Task StopAsync()
    {
        _stopping = true;
        try { StopTimer(); } catch { }
        // トレイの「終了」は画面側からこれを待つ。Funnel の停止と
        // WaitForExit(5000) を UI スレッドで続けさせないよう、裏で回す
        return Task.Run(() => StopOwnedAsync("アプリの終了"));
    }

    async Task StopOwnedAsync(string why)
    {
        await StopFunnelAsync(why);
        if (_pocketBase is not null)
        {
            Log.Write($"relay stopping our pocketbase ({why})");
            KillPocketBase();
        }
        else if (_externalPocketBase)
        {
            Log.Write("relay pocketbase was already running before us, leaving it alone");
            _externalPocketBase = false;
        }
        FunnelUrl = "";
        _funnelProblem = "";
        SetStatus("", "");
    }

    async Task StopFunnelAsync(string why)
    {
        if (_funnelOwned)
        {
            var ts = FindTailscale();
            var https = RelayLogic.IsValidFunnelPort(S.FunnelHttpsPort) ? S.FunnelHttpsPort : 443;
            if (ts is not null)
            {
                var (code, output) = await RunAsync(ts, new[]
                {
                    "funnel", "--yes", $"--https={https}", $"--set-path={RelayLogic.FunnelPath}", "off",
                }, 20);
                Log.Write(code == 0
                    ? $"relay funnel turned off ({why})"
                    : $"relay funnel off failed code={code}: {output.Trim()}");
                if (code == 0) { try { File.Delete(MarkerFile); } catch { } }
            }
            _funnelOwned = false;
        }
        else if (_funnelExternal)
        {
            Log.Write("relay funnel was already public before us, leaving it alone");
            _funnelExternal = false;
        }
    }

    void KillPocketBase()
    {
        var p = _pocketBase; _pocketBase = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                // PocketBaseはコンソールアプリで、窓が無いと穏やかな終了要求を送る先が無い。
                // SQLiteはWALで、強制終了でも次回起動時に回復する。
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
        }
        catch (Exception ex) { Log.Write("relay pocketbase stop: " + ex.Message); }
        finally { p.Dispose(); }
    }

    static int SafeExitCode(Process p) { try { return p.ExitCode; } catch { return -1; } }

    // アプリが落ちてもPocketBaseだけ残らないように、ジョブオブジェクトへ入れる。
    // きちんと終了したときは上の StopAsync が先に落とすので、これは保険。
    void AssignToJob(Process p)
    {
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                if (_job == IntPtr.Zero) return;
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    { LimitFlags = 0x00002000 /* KILL_ON_JOB_CLOSE */ },
                };
                var size = Marshal.SizeOf(info);
                var ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(_job, 9 /* ExtendedLimitInformation */, ptr, (uint)size);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            AssignProcessToJobObject(_job, p.Handle);
        }
        catch (Exception ex) { Log.Write("relay job object: " + ex.Message); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint length);
    [DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    public void Dispose()
    {
        StopTimer();
        _http.Dispose();
        if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
    }
}
