using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WakeMuse.VoiceVerbs.Windows;

/// <summary>
/// 前面ウィンドウと開く系。戻り値の形の正本は do.py の
/// ps_app_open / ps_url_open / ps_status で、ここはそれをアプリ側へ
/// 移したものになる。撮影が要らない形で、何が開いたかを構造で返す。
///
/// 開いた窓は、開く前に控えた窓の一覧との差で特定する。前面の変化で
/// 当てていた頃は、既に動いている Chrome の新しい窓（約200msで出るが
/// フォアグラウンド制限で前面にならない）を一度も特定できず、待ち上限
/// まで待ったうえで無関係な前面の題名を結果へ入れていた（2026-12-20
/// 実機）。検証は報告の但し書きのためではなく、仕事を終えるために使う。
/// 特定した窓を頼まれた画面へ置き、前に出し、前面がその窓か確かめ、
/// 出ていなければ出し直す。判定の順番は WindowIdentification にある。
///
/// monitor_rect は手元が台帳から解決して渡す。アプリはモニターの役割を
/// 知らないし、知る必要も無い。負の座標を持つ画面も
/// そのまま使う。
/// </summary>
public sealed class Win32WindowOps : IWindowOps, IWarmerHost
{
    // ── 読む分 ───────────────────────────────────────────────────────────────

    public ForegroundInfo Foreground()
    {
        var hwnd = Native.GetForegroundWindow();
        return Describe(hwnd);
    }

    static ForegroundInfo Describe(IntPtr hwnd, Func<int, string?>? nameOf = null)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return new ForegroundInfo(Native.Title(hwnd),
            nameOf is null ? Native.ProcessName((int)pid, null) : nameOf((int)pid), (int)pid,
            hwnd.ToInt64(), Native.MonitorDevice(hwnd), Native.Rect(hwnd));
    }

    /// <summary>
    /// PID からプロセス名への覚え書き。寿命は列挙1回か、窓が出るのを
    /// 待つ間だけに閉じる。開始時刻も一緒に覚えて、引くたびに今の
    /// プロセスの開始時刻と突き合わせるので、待ちの間にアプリが終わって
    /// PID が別のアプリへ再利用されても、古い名前を信じることはない。
    /// 開くのは制限つき照会のハンドル1つで、覚え書きに当たった回は
    /// 実行ファイルのパス照会（DOS パスへの変換まで走る分）を省く。
    /// </summary>
    sealed class ProcessNames
    {
        readonly Dictionary<int, (long Start, string? Name)> _seen = new();
        public string? Of(int pid) => Native.ProcessName(pid, _seen);
    }

    /// <summary>
    /// 列挙1回の中の引き方。同じPIDの窓がいくつあっても、開くのは
    /// その列挙で1回までにする（列挙の途中でPIDが再利用される窓は、
    /// 題名も含めて次の列挙で作り直される）。
    /// </summary>
    static Func<int, string?> NameLookup(ProcessNames memo)
    {
        var local = new Dictionary<int, string?>();
        return pid => local.TryGetValue(pid, out var name) ? name : local[pid] = memo.Of(pid);
    }

    public IReadOnlyList<WindowInfo> Windows()
    {
        var foreground = Native.GetForegroundWindow();
        var nameOf = NameLookup(new ProcessNames());
        // 題名で絞って60件に切ってから、残りの素性だけを開く
        return Native.TopLevelWindows()
            .Select(hwnd => (Hwnd: hwnd, Title: Native.Title(hwnd)))
            .Where(w => w.Title.Length > 0)
            .Take(60)
            .Select(w =>
            {
                Native.GetWindowThreadProcessId(w.Hwnd, out var pid);
                return new WindowInfo(w.Title, nameOf((int)pid), (int)pid,
                    Native.MonitorDevice(w.Hwnd), w.Hwnd == foreground);
            })
            .ToList();
    }

    // ── 開く分 ───────────────────────────────────────────────────────────────

    public async Task<OpenOutcome> OpenAppAsync(OpenAppRequest request, CancellationToken token)
    {
        var degraded = new List<string>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var beforeWindows = Snapshot();
        var foregroundBefore = Foreground();
        var expected = ExpectedProcesses(request);
        // 既に開いているアプリは新しく起こさない。声で「プレミア開いて」と
        // 言ったときに二重起動するのは事故だ。台帳にプロセス名が無くても、
        // 実行ファイルやショートカットの実体から分かれば同じ扱いにする
        if (!request.New && expected.Count > 0 && !expected.All(GenericProcesses.Contains)
            && WindowIdentification.ExistingMatch(beforeWindows, expected,
                Environment.ProcessId, foregroundBefore.Hwnd) is { } running)
        {
            var done = await PlaceAndBringAsync(running.Hwnd, request.MonitorRect,
                degraded, token).ConfigureAwait(false);
            var window = DescribeWindow(new IntPtr(running.Hwnd));
            return new OpenOutcome(null, null, new()
            {
                ["already_running"] = true,
                ["how"] = "foreground",
                ["label"] = request.Label,
                ["pid"] = window.Pid,
                ["title"] = window.Title,
                ["window"] = window.ToJson(),
                ["identification"] = "already_running",
                ["appeared_ms"] = 0,
                ["foreground_before"] = foregroundBefore.ToJson(),
                ["foreground"] = Foreground().ToJson(),
                ["foreground_is_target"] = done.Foreground,
                ["foreground_method"] = done.Method,
                ["placed"] = done.Placed,
                ["verified"] = done.Foreground,
            }, degraded);
        }

        string how;
        var label = request.Label;
        Dictionary<string, object?>? resolved = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(request.Path))
            {
                if (!File.Exists(request.Path) && !Directory.Exists(request.Path))
                    return new OpenOutcome("not_found", $"パスがありません: {request.Path}",
                        new() { ["label"] = label, ["path"] = request.Path }, degraded);
                how = "path";
                Start(new ProcessStartInfo(request.Path, request.Args ?? "")
                {
                    UseShellExecute = true,
                    WorkingDirectory = !string.IsNullOrWhiteSpace(request.WorkingDirectory)
                        && Directory.Exists(request.WorkingDirectory)
                        ? request.WorkingDirectory
                        : Directory.Exists(request.Path) ? request.Path
                        : Path.GetDirectoryName(request.Path) ?? "",
                });
            }
            else if (!string.IsNullOrWhiteSpace(request.Uri))
            {
                how = "uri";
                Start(new ProcessStartInfo(request.Uri) { UseShellExecute = true });
            }
            else if (!string.IsNullOrWhiteSpace(request.AppId))
            {
                how = "app_id";
                Start(new ProcessStartInfo(@"shell:AppsFolder\" + request.AppId)
                {
                    UseShellExecute = true,
                });
            }
            else
            {
                // 台帳にパスが無いときの最後の手。スタートメニューの
                // ショートカット名で探し、割れたら候補をそのまま返す
                label ??= request.Query;
                var hits = StartMenuShortcuts(request.Query ?? label ?? "");
                if (hits.Count == 0)
                    return new OpenOutcome("not_found",
                        $"スタートメニューに「{label}」が見つかりません",
                        new() { ["label"] = label }, degraded);
                if (hits.Count > 1)
                    return new OpenOutcome("ambiguous", $"{label} は {hits.Count}件に当たります",
                        new()
                        {
                            ["label"] = label,
                            ["query"] = label,
                            ["source"] = "start_menu",
                            ["candidates"] = hits.Select(h => (object?)new Dictionary<string, object?>
                            {
                                ["id"] = "start:" + h.Name,
                                ["label"] = h.Name,
                                ["target"] = new InstalledApp(h.Name, h.Path).TargetJson(),
                                ["process"] = null,
                                ["detail"] = h.Path,
                            }).ToList(),
                        }, degraded);
                how = "start_menu";
                label = hits[0].Name;
                expected = ExpectedFromPath(hits[0].Path);
                // 台帳へ覚える材料。ここを返さないと2回目も検索になる
                resolved = new Dictionary<string, object?>
                {
                    ["key"] = new string(hits[0].Name.ToLowerInvariant()
                        .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-'),
                    ["label"] = hits[0].Name,
                    ["target"] = new InstalledApp(hits[0].Name, hits[0].Path).TargetJson(),
                    ["process"] = null,
                    ["aliases"] = new List<object?>(),
                    ["note"] = "スタートメニューのショートカットから解決",
                };
                degraded.Add("start_menu_shortcut_only");
                Start(new ProcessStartInfo(hits[0].Path) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            return new OpenOutcome("app_error", $"起動できませんでした: {ex.Message}",
                new() { ["label"] = label }, degraded);
        }

        var opened = await WaitPlaceAndBringAsync(beforeWindows, foregroundBefore,
            expected, request.WaitSec, request.MonitorRect, watch, degraded, token)
            .ConfigureAwait(false);
        return new OpenOutcome(null, null, new()
        {
            ["already_running"] = false,
            ["how"] = how,
            ["label"] = label,
            // 特定できていない回に前面の題名やpidを入れると、読み上げが
            // 無関係なアプリを開いたことにする。前面は foreground に別で残る
            ["pid"] = opened.Window?.Pid,
            ["title"] = opened.Window?.Title,
            ["window"] = opened.Window?.ToJson(),
            ["identification"] = opened.How,
            ["appeared_ms"] = opened.AppearedMs,
            ["foreground_before"] = foregroundBefore.ToJson(),
            ["foreground"] = Foreground().ToJson(),
            ["foreground_is_target"] = opened.Foreground,
            ["foreground_method"] = opened.Method,
            ["placed"] = opened.Placed,
            ["verified"] = opened.Verified,
            ["resolved_entry"] = resolved,
        }, degraded);
    }

    public IReadOnlyList<MonitorInfo> Monitors() => Native.Monitors();

    public (IReadOnlyList<string>, IReadOnlyList<string>) AudioDevices()
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        IReadOnlyList<string> Names(NAudio.CoreAudioApi.DataFlow flow) => enumerator
            .EnumerateAudioEndPoints(flow, NAudio.CoreAudioApi.DeviceState.Active)
            .Select(d => d.FriendlyName).ToList();
        return (Names(NAudio.CoreAudioApi.DataFlow.Render),
                Names(NAudio.CoreAudioApi.DataFlow.Capture));
    }

    public async Task<OpenOutcome> OpenUrlAsync(OpenUrlRequest request, CancellationToken token)
    {
        var degraded = new List<string>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var beforeWindows = Snapshot();
        var foregroundBefore = Foreground();
        // 台帳のブラウザはスタートメニューの .lnk のことが多く、そのままでは
        // --new-window を渡せない。実体へ解決してから引数つきで開く
        var browser = ShortcutResolver.BrowserLaunch(request.BrowserPath);
        var resolvedShortcut = browser is not null && ShortcutResolver.IsShortcut(request.BrowserPath);
        try
        {
            if (browser is not null)
            {
                var info = new ProcessStartInfo(browser.Exe) { UseShellExecute = false };
                if (browser.WorkingDirectory is not null)
                    info.WorkingDirectory = browser.WorkingDirectory;
                foreach (var arg in browser.Args) info.ArgumentList.Add(arg);
                if (request.NewWindow) info.ArgumentList.Add("--new-window");
                info.ArgumentList.Add(request.Url);
                Start(info);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(request.BrowserPath))
                    degraded.Add(ShortcutResolver.IsShortcut(request.BrowserPath)
                        ? "browser_shortcut_unresolved_used_default"
                        : "browser_path_missing_used_default");
                Start(new ProcessStartInfo(request.Url) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            return new OpenOutcome("app_error", $"URL を開けませんでした: {ex.Message}",
                new() { ["url"] = request.Url }, degraded);
        }

        // ブラウザの実体が分かれば、そのプロセスの新しい窓を探す。
        // 既定ブラウザへ落とした回は相手が分からないので、増えた窓で当てる
        var expected = browser is not null
            ? new List<string> { Path.GetFileNameWithoutExtension(browser.Exe) }
            : new List<string>();
        var opened = await WaitPlaceAndBringAsync(beforeWindows, foregroundBefore,
            expected, request.WaitSec, request.MonitorRect, watch, degraded, token)
            .ConfigureAwait(false);
        return new OpenOutcome(null, null, new()
        {
            ["url"] = request.Url,
            // 特定できていない回の title は空のままにする。前面の題名を
            // 入れると無関係なアプリ名を読み上げてしまう
            ["title"] = opened.Window?.Title,
            ["process"] = opened.Window?.Process,
            ["pid"] = opened.Window?.Pid,
            ["window"] = opened.Window?.ToJson(),
            ["identification"] = opened.How,
            ["appeared_ms"] = opened.AppearedMs,
            ["foreground_before"] = foregroundBefore.ToJson(),
            ["foreground"] = Foreground().ToJson(),
            ["foreground_is_target"] = opened.Foreground,
            ["foreground_method"] = opened.Method,
            ["placed"] = opened.Placed,
            ["verified"] = opened.Verified,
            ["browser_shortcut_resolved"] = resolvedShortcut,
        }, degraded);
    }

    static void Start(ProcessStartInfo info)
    {
        using var process = Process.Start(info);
    }

    // ── 窓の特定・配置・前面化 ───────────────────────────────────────────────

    /// <summary>
    /// 既に窓が居ても「そのアプリが開いている」とは言えない相手。
    /// フォルダを開くたびに explorer の既存窓を出してしまうと、頼んだ
    /// フォルダは一度も開かない。
    /// </summary>
    static readonly HashSet<string> GenericProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "cmd", "powershell", "pwsh", "conhost", "rundll32",
    };

    /// <summary>
    /// 見えている窓の一覧。最小化している分も含め、Z順を保つ。
    /// 覚え書きを渡した回は、前に見たPIDの名前を（開始時刻を確かめて）
    /// 使い回す。窓が出るのを待つ間はこれが数十回走るので、毎回
    /// 全PIDの実行ファイルを聞き直す分がそのまま待ちの重さになっていた。
    /// </summary>
    static List<WindowSnapshotEntry> Snapshot(ProcessNames? memo = null)
    {
        var nameOf = NameLookup(memo ?? new ProcessNames());
        return Native.TopLevelWindows(includeMinimized: true)
            .Select(hwnd => DescribeWindow(hwnd, nameOf)).ToList();
    }

    static WindowSnapshotEntry DescribeWindow(IntPtr hwnd, Func<int, string?>? nameOf = null)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return new WindowSnapshotEntry(hwnd.ToInt64(), Native.Title(hwnd),
            nameOf is null ? Native.ProcessName((int)pid, null) : nameOf((int)pid),
            (int)pid, Native.ClassName(hwnd), Native.IsIconic(hwnd),
            Native.Rect(hwnd), Native.MonitorDevice(hwnd));
    }

    /// <summary>
    /// 頼まれた相手のプロセス名。台帳の申告を先にし、実行ファイル名と
    /// ショートカットの実体で補う。フォルダは explorer、URI とアプリIDは
    /// 開いてみるまで相手が分からないので空のまま返す。
    /// </summary>
    static List<string> ExpectedProcesses(OpenAppRequest request)
    {
        var expected = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Process)) expected.Add(request.Process.Trim());
        foreach (var name in ExpectedFromPath(request.Path))
            if (!expected.Contains(name, StringComparer.OrdinalIgnoreCase)) expected.Add(name);
        return expected;
    }

    static List<string> ExpectedFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new List<string>();
        if (Directory.Exists(path)) return new List<string> { "explorer" };
        if (ShortcutResolver.IsShortcut(path))
        {
            // 起動はショートカットのまま（オプションは登録が正本）で、
            // 実体を見るのは窓の特定のためだけだ
            var target = ShortcutResolver.BrowserLaunch(path)?.Exe;
            return target is null
                ? new List<string>()
                : new List<string> { Path.GetFileNameWithoutExtension(target) };
        }

        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? new List<string> { Path.GetFileNameWithoutExtension(path) }
            : new List<string>();
    }

    sealed record OpenedWindow(WindowSnapshotEntry? Window, string? How, long? AppearedMs,
        bool Foreground, string? Method, bool Placed)
    {
        /// <summary>窓を特定できて、前面がその窓だと確かめられた回だけ。</summary>
        public bool Verified => Window is not null && Foreground;
    }

    /// <summary>
    /// 開いた窓が出るのを待ち、頼まれた画面へ置いて前に出す。
    ///
    /// 強い候補（新しい窓）は見えた時点で受け入れるので、普段は待ち上限と
    /// 無関係に数百msで戻る。弱い候補（題名の変化、別のプロセスの窓、
    /// 起動画面らしい窓）は、本命が続けて出るかもしれない分だけ少し待って
    /// から受け入れる。上限まで待つのは、何も見えなかった回だけだ。
    /// </summary>
    async Task<OpenedWindow> WaitPlaceAndBringAsync(
        List<WindowSnapshotEntry> beforeWindows, ForegroundInfo foregroundBefore,
        List<string> expected, int waitSec, WindowRect? rect,
        System.Diagnostics.Stopwatch watch, List<string> degraded, CancellationToken token,
        bool bringToFront = true)
    {
        var before = beforeWindows.ToDictionary(w => w.Hwnd);
        var deadline = Math.Max(0, waitSec) * 1000L;
        IdentifiedWindow? pending = null;
        long pendingSince = 0;
        IdentifiedWindow? identified = null;
        // 覚え書きはこの待ちの間だけ生きる。開始時刻つきなので、待ちの
        // 間にPIDが再利用されても古い名前には当たらない
        var names = new ProcessNames();

        while (true)
        {
            var now = Snapshot(names);
            var foreground = Native.GetForegroundWindow().ToInt64();
            var found = WindowIdentification.Find(before, now, foregroundBefore.Hwnd,
                foreground, expected, Environment.ProcessId);
            var elapsed = watch.ElapsedMilliseconds;

            if (found is not null)
            {
                var grace = found.Rank switch
                {
                    0 => found.Window.LooksLikeMainWindow ? 0 : 1200,
                    1 => 600,
                    _ => 900,
                };
                if (grace == 0)
                {
                    identified = found;
                    break;
                }

                if (pending is null || pending.Window.Hwnd != found.Window.Hwnd
                    || pending.Rank != found.Rank)
                {
                    pending = found;
                    pendingSince = elapsed;
                }
                else if (elapsed - pendingSince >= grace)
                {
                    identified = found;
                    break;
                }
            }

            if (elapsed >= deadline)
            {
                identified = pending ?? WindowIdentification.Find(before, Snapshot(names),
                    foregroundBefore.Hwnd, Native.GetForegroundWindow().ToInt64(),
                    expected, Environment.ProcessId, allowExisting: true);
                break;
            }

            // 出る窓はたいてい最初の1秒に出るので、そこだけ細かく見る。
            // 以後は150ms間隔で、遅い起動の待ちに列挙を回し続けない
            await Task.Delay(elapsed < 1000 ? 60 : 150, token).ConfigureAwait(false);
        }

        if (identified is null)
        {
            degraded.Add("open_unverified");
            return new OpenedWindow(null, null, null, false, null, false);
        }

        var appearedMs = watch.ElapsedMilliseconds;
        if (identified.Rank == 3) degraded.Add("open_unverified_existing_window");
        if (!bringToFront)
            return new OpenedWindow(DescribeWindow(new IntPtr(identified.Window.Hwnd)),
                identified.How, appearedMs, false, null, false);

        var done = await PlaceAndBringAsync(identified.Window.Hwnd, rect, degraded, token)
            .ConfigureAwait(false);
        var window = DescribeWindow(new IntPtr(identified.Window.Hwnd));
        // ブラウザは「無題」で出てから題名が埋まる。窓はもう前に居るので、
        // これは結果データのためだけの短い待ちで、長くは待たない
        var settle = System.Diagnostics.Stopwatch.StartNew();
        while ((window.Title.Length == 0 || window.Title.StartsWith("無題", StringComparison.Ordinal)
                || window.Title.StartsWith("Untitled", StringComparison.OrdinalIgnoreCase))
               && settle.ElapsedMilliseconds < 300)
        {
            await Task.Delay(60, token).ConfigureAwait(false);
            window = DescribeWindow(new IntPtr(identified.Window.Hwnd));
        }

        return new OpenedWindow(window, identified.How, appearedMs,
            Native.GetForegroundWindow().ToInt64() == identified.Window.Hwnd,
            done.Method, done.Placed);
    }

    /// <summary>
    /// 特定した窓を置いて前に出し、前面がその窓か確かめる。出ていなければ
    /// 一度だけ出し直す。配置の対象は常に特定した窓で、前面の別アプリを
    /// 動かすことはない。
    /// </summary>
    static async Task<(bool Foreground, string? Method, bool Placed)> PlaceAndBringAsync(
        long hwnd, WindowRect? rect, List<string> degraded, CancellationToken token)
    {
        var handle = new IntPtr(hwnd);
        var placed = Place(handle, rect, degraded);
        var (foreground, method) = Native.BringToFront(handle);
        if (!foreground)
        {
            // 出たばかりの窓は、まだ入力を受けられる形になっていないことがある
            await Task.Delay(180, token).ConfigureAwait(false);
            (foreground, method) = Native.BringToFront(handle);
        }

        if (!foreground) degraded.Add("foreground_denied");
        return (foreground, method, placed);
    }

    static (IntPtr Hwnd, int Pid)? MainWindowOf(string processName)
    {
        try
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    try
                    {
                        if (process.MainWindowHandle != IntPtr.Zero)
                            return (process.MainWindowHandle, process.Id);
                    }
                    catch
                    {
                        // 権限の違うプロセスはハンドルが読めないことがある
                    }
                }
            }
        }
        catch
        {
            // 列挙自体が転んだら「居ない」として進む
        }

        return null;
    }

    public IReadOnlyList<InstalledApp> InstalledApps() => AllShortcuts()
        .GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
        .OrderBy(h => h.Name, StringComparer.CurrentCulture)
        .Select(h => new InstalledApp(h.Name, h.Path)).ToList();

    static List<(string Name, string Path)> AllShortcuts()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
        };
        var all = new List<(string, string)>();
        foreach (var root in roots.Where(r => r.Length > 0 && Directory.Exists(r)))
            foreach (var pattern in new[] { "*.lnk", "*.url" })
                try
                {
                    all.AddRange(Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
                        .Select(p => (Path.GetFileNameWithoutExtension(p), p)));
                }
                catch { /* 読めないフォルダは飛ばす */ }
        return all;
    }

    static List<(string Name, string Path)> StartMenuShortcuts(string label)
    {
        var all = AllShortcuts();
        var exact = all.Where(h => string.Equals(h.Item1, label, StringComparison.OrdinalIgnoreCase))
            .GroupBy(h => h.Item1, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        if (exact.Count > 0) return exact;
        return all.Where(h => h.Item1.Contains(label, StringComparison.OrdinalIgnoreCase))
            .GroupBy(h => h.Item1, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Take(8).ToList();
    }

    static bool Place(IntPtr hwnd, WindowRect? rect, List<string> degraded)
    {
        if (rect is null) return false;
        try
        {
            Native.ShowWindow(hwnd, Native.SwRestore);
            var moved = Native.MoveWindow(hwnd, rect.X, rect.Y, rect.Width, rect.Height, true);
            if (!moved) degraded.Add("placement_failed");
            return moved;
        }
        catch
        {
            degraded.Add("placement_failed");
            return false;
        }
    }

    // ── window.focus / window.close ─────────────────────────────────────────

    IntPtr? Find(string? titleContains, int? pid)
    {
        if (pid is null && string.IsNullOrWhiteSpace(titleContains)) return null;
        foreach (var hwnd in Native.TopLevelWindows(includeMinimized: true))
        {
            // 決めるのはPIDと題名だけ。プロセス名もモニターも開かない
            if (pid is { } p)
            {
                Native.GetWindowThreadProcessId(hwnd, out var windowPid);
                if ((int)windowPid != p) continue;
            }
            if (!string.IsNullOrWhiteSpace(titleContains)
                && !Native.Title(hwnd).Contains(titleContains, StringComparison.OrdinalIgnoreCase)) continue;
            return hwnd;
        }

        return null;
    }

    public OpenOutcome Focus(string? titleContains, int? pid)
    {
        if (Find(titleContains, pid) is not { } hwnd)
            return new OpenOutcome("not_found", "そのウィンドウが見つかりません",
                new() { ["title_contains"] = titleContains, ["pid"] = pid }, Array.Empty<string>());
        var foregroundBefore = Foreground();
        var (foreground, method) = Native.BringToFront(hwnd);
        if (!foreground) (foreground, method) = Native.BringToFront(hwnd);
        var window = DescribeWindow(hwnd);
        return new OpenOutcome(null, null, new()
        {
            ["title"] = window.Title,
            ["process"] = window.Process,
            ["pid"] = window.Pid,
            ["window"] = window.ToJson(),
            ["foreground_before"] = foregroundBefore.ToJson(),
            ["foreground"] = Foreground().ToJson(),
            ["foreground_is_target"] = foreground,
            ["foreground_method"] = method,
            ["verified"] = foreground,
        }, foreground ? Array.Empty<string>() : new[] { "foreground_denied" });
    }

    public async Task<OpenOutcome> CloseAsync(string? titleContains, int? pid, bool force,
        CancellationToken token)
    {
        if (Find(titleContains, pid) is not { } hwnd)
            return new OpenOutcome("not_found", "そのウィンドウが見つかりません",
                new() { ["title_contains"] = titleContains, ["pid"] = pid }, Array.Empty<string>());
        var info = Describe(hwnd);
        var degraded = new List<string>();

        if (force)
        {
            // 取り消せない操作は動詞の中でここだけ。明示指定のときだけ通る
            try
            {
                using var process = Process.GetProcessById(info.Pid);
                process.Kill(entireProcessTree: false);
            }
            catch (Exception ex)
            {
                return new OpenOutcome("app_error", $"強制終了できませんでした: {ex.Message}",
                    new() { ["title"] = info.Title, ["pid"] = info.Pid }, degraded);
            }

            degraded.Add("force_killed");
            return new OpenOutcome(null, null, new()
            {
                ["closed"] = true,
                ["title"] = info.Title,
                ["asked_to_save"] = false,
                ["forced"] = true,
            }, degraded);
        }

        var beforeWindows = Native.TopLevelWindows().ToHashSet();
        Native.PostMessage(hwnd, Native.WmClose, IntPtr.Zero, IntPtr.Zero);
        var deadline = DateTimeOffset.Now + TimeSpan.FromSeconds(2);
        while (DateTimeOffset.Now < deadline && Native.IsWindow(hwnd))
            await Task.Delay(150, token).ConfigureAwait(false);

        var closed = !Native.IsWindow(hwnd);
        var askedToSave = false;
        if (!closed)
        {
            // 保存の確認は同じプロセスの新しいウィンドウとして出るのが通例。
            // 出ていなければ「閉じなかった」とだけ言い、保存の話にしない
            askedToSave = Native.TopLevelWindows()
                .Where(h => !beforeWindows.Contains(h))
                .Any(h =>
                {
                    Native.GetWindowThreadProcessId(h, out var windowPid);
                    return (int)windowPid == info.Pid;
                });
            degraded.Add(askedToSave ? "save_dialog_open" : "window_still_open");
        }

        return new OpenOutcome(null, null, new()
        {
            ["closed"] = closed,
            ["title"] = info.Title,
            ["asked_to_save"] = askedToSave,
            ["forced"] = false,
        }, degraded);
    }

    // ── 温め ─────────────────────────────────────────────────────────────────

    public WarmOutcome Check(WarmTarget target)
    {
        var hwnd = WarmWindow(target);
        return new WarmOutcome(hwnd is not null, false, new()
        {
            ["window_title"] = hwnd is { } h ? Native.Title(h) : null,
            ["process_running"] = target.Process is not null && MainWindowOf(target.Process) is not null,
        }, hwnd is null && target.TitleContains is null
            ? new[] { "presence_is_process_only" } : Array.Empty<string>());
    }

    IntPtr? WarmWindow(WarmTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.TitleContains))
        {
            // 温めの定期確認で繰り返し走る。題名に当たった窓の分だけ
            // プロセス名を開く
            var nameOf = NameLookup(new ProcessNames());
            foreach (var hwnd in Native.TopLevelWindows(includeMinimized: true))
            {
                if (!Native.Title(hwnd).Contains(target.TitleContains, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(target.Process))
                {
                    Native.GetWindowThreadProcessId(hwnd, out var pid);
                    if (!string.Equals(nameOf((int)pid), target.Process, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                return hwnd;
            }

            return null;
        }

        // 題名の手がかりが無ければ、ブラウザが動いていることまでしか言えない。
        // タブの中身までは見ない（履歴にも Cookie にも触らない）
        return target.Process is not null ? MainWindowOf(target.Process)?.Hwnd : null;
    }

    public async Task<WarmOutcome> EnsureAsync(WarmTarget target, CancellationToken token)
    {
        var existing = Check(target);
        if (existing.Present) return existing;

        var degraded = new List<string>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var beforeWindows = Snapshot();
        var before = Foreground();
        var warmBrowser = ShortcutResolver.BrowserLaunch(target.BrowserPath);
        try
        {
            if (warmBrowser is { } browser)
            {
                var info = new ProcessStartInfo(browser.Exe)
                {
                    UseShellExecute = false,
                    WindowStyle = target.Minimized ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal,
                };
                if (browser.WorkingDirectory is not null)
                    info.WorkingDirectory = browser.WorkingDirectory;
                foreach (var arg in browser.Args) info.ArgumentList.Add(arg);
                info.ArgumentList.Add("--new-window");
                foreach (var arg in SplitArgs(target.Args)) info.ArgumentList.Add(arg);
                info.ArgumentList.Add(target.Url);
                Start(info);
            }
            else
            {
                degraded.Add(ShortcutResolver.IsShortcut(target.BrowserPath)
                    ? "browser_shortcut_unresolved_used_default"
                    : "browser_path_missing_used_default");
                Start(new ProcessStartInfo(target.Url) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            return new WarmOutcome(false, false, new() { ["error"] = ex.Message },
                new[] { "warm_launch_failed" });
        }

        // 温めは裏の仕事なので、窓の特定までで止めて前面へは出さない
        var expected = target.Process is not null
            ? new List<string> { target.Process }
            : warmBrowser is not null
                ? new List<string> { Path.GetFileNameWithoutExtension(warmBrowser.Exe) }
                : new List<string>();
        var opened = await WaitPlaceAndBringAsync(beforeWindows, before, expected, 8,
            null, watch, degraded, token, bringToFront: false).ConfigureAwait(false);
        var hwnd = WarmWindow(target)
                   ?? (opened.Window is { } w ? new IntPtr(w.Hwnd) : null);
        if (hwnd is { } window)
        {
            if (target.MonitorRect is not null) Place(window, target.MonitorRect, degraded);
            if (target.Minimized)
            {
                Native.ShowWindow(window, Native.SwMinimize);
                // 温めは裏の仕事なので、前面は本人のものへ戻す
                if (before.Hwnd != 0) Native.BringToFront(new IntPtr(before.Hwnd));
            }
        }
        else
        {
            degraded.Add("warm_unverified");
        }

        return new WarmOutcome(hwnd is not null, true, new()
        {
            ["window_title"] = hwnd is { } h ? Native.Title(h) : null,
            ["minimized"] = target.Minimized && hwnd is not null,
        }, degraded);
    }

    static IEnumerable<string> SplitArgs(string? args) =>
        string.IsNullOrWhiteSpace(args)
            ? Array.Empty<string>()
            : args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ── Win32 ────────────────────────────────────────────────────────────────

    static class Native
    {
        public const int SwRestore = 9;
        public const int SwMinimize = 6;
        public const uint WmClose = 0x0010;

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        // GetWindowText は相手へ WM_GETTEXT を送るので、固まったアプリが
        // 1つあるだけで列挙が引きずられる。控えてある題名を直接読む
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int InternalGetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")]
        static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool r);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr SetActiveWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int t, uint flags);
        [DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool PeekMessage(out Msg msg, IntPtr h, uint min, uint max, uint remove);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)]
        struct Msg { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoNative info);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RectNative rect);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr param);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint command);
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc callback, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice info, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out int value, int size);

        delegate bool EnumProc(IntPtr hwnd, IntPtr param);
        delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref RectNative rect, IntPtr param);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DisplayDevice
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        public static List<MonitorInfo> Monitors()
        {
            var result = new List<MonitorInfo>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr dc, ref RectNative clip, IntPtr param) =>
            {
                var info = new MonitorInfoNative { Size = Marshal.SizeOf<MonitorInfoNative>(), Device = "" };
                if (!GetMonitorInfo(monitor, ref info)) return true;
                var primary = (info.Flags & 1) != 0;   // MONITORINFOF_PRIMARY
                // キーは EDID 由来の DeviceID（MONITOR\型番\個体）から作る。
                // DISPLAY2 のようなデバイス名は抜き差しで変わる
                string? hardware = null, label = null;
                var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>(),
                    DeviceName = "", DeviceString = "", DeviceID = "", DeviceKey = "" };
                if (EnumDisplayDevices(info.Device, 0, ref device, 0))
                {
                    label = device.DeviceString;
                    var parts = device.DeviceID.Split('\\');
                    if (parts.Length >= 3) hardware = parts[1] + "-" + parts[2];
                }
                static string Clean(string s) => new string(s.ToLowerInvariant()
                    .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
                var key = primary ? "main"
                    : hardware is not null ? "mon-" + Clean(hardware)
                    : Clean(info.Device);
                double? dpi = GetDpiForMonitor(monitor, 0, out var x, out _) == 0 && x > 0
                    ? Math.Round(x / 96.0, 3) : null;
                result.Add(new MonitorInfo(key, primary ? "メイン" : label, info.Device,
                    new WindowRect(info.Monitor.Left, info.Monitor.Top,
                        info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top),
                    new WindowRect(info.Work.Left, info.Work.Top,
                        info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top),
                    primary, dpi));
                return true;
            }, IntPtr.Zero);
            // 同じ型番が2枚でも個体部分で分かれるが、取れなかった回だけ連番で分ける
            for (var i = 0; i < result.Count; i++)
                if (result.Count(m => m.Key == result[i].Key) > 1 && result[i].Key != "main")
                    result[i] = result[i] with { Key = result[i].Key + "-" + (i + 1) };
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RectNative { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MonitorInfoNative
        {
            public int Size;
            public RectNative Monitor;
            public RectNative Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        public static string Title(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            var text = new StringBuilder(1024);
            InternalGetWindowText(hwnd, text, text.Capacity);
            return text.ToString();
        }

        /// <summary>
        /// プロセス名（実行ファイル名から拡張子を外したもの）。覚え書きが
        /// ある回は、まず今のプロセスの開始時刻を確かめて、同じプロセス
        /// だと分かったときだけ名前を使い回す。開けなかったPIDは覚えない。
        /// 次の列挙で同じPIDが開ける相手に替わっていることがあるためだ。
        /// </summary>
        public static string? ProcessName(int pid, Dictionary<int, (long Start, string? Name)>? seen)
        {
            if (pid <= 0) return null;
            const uint queryLimitedInformation = 0x1000;
            var process = OpenProcess(queryLimitedInformation, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                long start = 0;
                var timed = seen is not null
                    && GetProcessTimes(process, out start, out _, out _, out _);
                if (timed && seen!.TryGetValue(pid, out var known) && known.Start == start)
                    return known.Name;
                var name = new StringBuilder(1024);
                var size = name.Capacity;
                var ok = QueryFullProcessImageNameW(process, 0, name, ref size);
                if (!ok && size > name.Capacity)
                {
                    name = new StringBuilder(size);
                    size = name.Capacity;
                    ok = QueryFullProcessImageNameW(process, 0, name, ref size);
                }

                // 取れなかった分も、同じプロセスの間は覚えて聞き直さない
                var result = ok ? Path.GetFileNameWithoutExtension(name.ToString()) : null;
                if (timed) seen![pid] = (start, result);
                return result;
            }
            finally { CloseHandle(process); }
        }

        public static string? ClassName(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            var text = new StringBuilder(256);
            return GetClassName(hwnd, text, text.Capacity) > 0 ? text.ToString() : null;
        }

        /// <summary>
        /// 窓を前に出して、前面が本当にその窓になったかを返す。
        ///
        /// SetForegroundWindow だけでは足りない。Windows は、前面の
        /// プロセスでも直前に入力を受けたプロセスでもない相手からの
        /// 前面化を弾き、タスクバーの点滅に変えてしまう。声で頼まれた
        /// ときのこのアプリはまさにその位置に居るし、フォアグラウンド
        /// ロックの期限が実質無限に設定された機械では、待っても解けない
        /// （2026-12-20 実機で 2147483647ms、SetForegroundWindow は
        /// false）。戻り値を見ずに済んだことにしていたのが元の穴だ。
        ///
        /// 手は穏やかな順に試し、そのたびに前面を確かめる。入力キューを
        /// 前面のスレッドと一時的に共有する AttachThreadInput が本命で、
        /// 共有は必ず finally で解く。Alt キーの合成のような、本人に
        /// 見える副作用のある手は使わない。最後まで前面にならなければ、
        /// 少なくとも窓が目に見えるように Z順の先頭へ上げてから、
        /// 前面にはならなかったと正直に返す。
        /// </summary>
        public static (bool Foreground, string? Method) BringToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return (false, null);
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            if (GetForegroundWindow() == hwnd) return (true, "already");

            SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd) return (true, "plain");

            // 入力キューが無いスレッドは AttachThreadInput が失敗する
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            var current = GetCurrentThreadId();
            var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var targetThread = GetWindowThreadProcessId(hwnd, out _);
            var attached = new List<uint>();
            try
            {
                foreach (var thread in new[] { foregroundThread, targetThread }.Distinct())
                    if (thread != 0 && thread != current && AttachThreadInput(current, thread, true))
                        attached.Add(thread);
                if (attached.Count > 0)
                {
                    // 共有中でも SetForegroundWindow の戻り値は false のまま
                    // 実際に前面が移ることがある（実機）。判定は前面そのもの
                    SetForegroundWindow(hwnd);
                    BringWindowToTop(hwnd);
                    SetActiveWindow(hwnd);
                }
            }
            finally
            {
                foreach (var thread in attached) AttachThreadInput(current, thread, false);
            }

            if (GetForegroundWindow() == hwnd) return (true, "attach_thread_input");

            // Alt+Tab が使う経路。未文書化だが入力を合成せず、窓を1つ
            // 前へ出すだけなので、本人の作業を壊す副作用が無い
            SwitchToThisWindow(hwnd, true);
            if (GetForegroundWindow() == hwnd) return (true, "switch_to_window");

            // 前面化は弾かれた（管理者権限の窓など）。せめて見える場所へ
            const uint noMoveNoSizeNoActivate = 0x0002 | 0x0001 | 0x0010;
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, noMoveNoSizeNoActivate);
            SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, noMoveNoSizeNoActivate);
            return (GetForegroundWindow() == hwnd, "raised_only");
        }

        public static WindowRect? Rect(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect)) return null;
            return new WindowRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }

        public static string? MonitorDevice(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            var monitor = MonitorFromWindow(hwnd, 2);   // MONITOR_DEFAULTTONEAREST
            if (monitor == IntPtr.Zero) return null;
            var info = new MonitorInfoNative { Size = Marshal.SizeOf<MonitorInfoNative>(), Device = "" };
            return GetMonitorInfo(monitor, ref info) ? info.Device : null;
        }

        public static List<IntPtr> TopLevelWindows(bool includeMinimized = false)
        {
            var windows = new List<IntPtr>();
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                if (!includeMinimized && IsIconic(hwnd)) return true;
                if (GetWindow(hwnd, 4) != IntPtr.Zero) return true;   // GW_OWNER: 所有された窓は除く
                // 別デスクトップ等で隠れている分（cloaked）は数えない
                if (DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;
                windows.Add(hwnd);
                return true;
            }, IntPtr.Zero);
            return windows;
        }
    }
}
