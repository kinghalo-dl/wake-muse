using System.Text.Json;

namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 温めておく先1件。特定のサービス前提にはしない。ログイン済みの
/// ウィンドウが要るのはブラウザのプロファイルの話なので、既定の
/// プロファイルのまま URL を新しいウィンドウで開いておけば、次に
/// 「音楽かけて」が来たときログイン画面から始まらずに済む。
/// 別プロファイルが要る人は Args に自分で書く。
/// </summary>
public sealed record WarmTarget
{
    public required string Url { get; init; }
    public string? Label { get; init; }
    public string? BrowserPath { get; init; }
    public string? Args { get; init; }
    /// <summary>既に温まっているかの判定に使うプロセス名。題名と併せて見る。</summary>
    public string? Process { get; init; }
    public string? TitleContains { get; init; }
    public WindowRect? MonitorRect { get; init; }
    /// <summary>前面を奪わないよう、開いたら最小化して元の前面へ戻す。</summary>
    public bool Minimized { get; init; } = true;
    public int CheckIntervalSec { get; init; } = 300;

    public Dictionary<string, object?> ToJson() => new()
    {
        ["url"] = Url,
        ["label"] = Label,
        ["browser_path"] = BrowserPath,
        ["args"] = Args,
        ["process"] = Process,
        ["title_contains"] = TitleContains,
        ["monitor_rect"] = MonitorRect?.ToJson(),
        ["minimized"] = Minimized,
        ["check_interval_sec"] = CheckIntervalSec,
    };

    public static WarmTarget FromArgs(VerbArgs args)
    {
        var url = args.RequireText("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            throw new BadArgsException("url は http / https の絶対 URL にしてください");
        var interval = args.Int("check_interval_sec") ?? 300;
        if (interval < 30) throw new BadArgsException("check_interval_sec は30秒以上にしてください");
        return new WarmTarget
        {
            Url = url,
            Label = args.Text("label"),
            BrowserPath = args.Text("browser_path"),
            Args = args.Text("args"),
            Process = args.Text("process"),
            TitleContains = args.Text("title_contains"),
            MonitorRect = args.Rect(),
            Minimized = args.Flag("minimized") ?? true,
            CheckIntervalSec = interval,
        };
    }
}

public sealed record WarmOutcome(bool Present, bool Launched, Dictionary<string, object?> Data,
    IReadOnlyList<string> Degraded);

public interface IWarmerHost
{
    /// <summary>既に居るかだけを見る。何も開かない。</summary>
    WarmOutcome Check(WarmTarget target);
    /// <summary>居なければ開いて、前面を奪わない形に畳む。</summary>
    Task<WarmOutcome> EnsureAsync(WarmTarget target, CancellationToken token);
}

/// <summary>
/// ログイン済みメディア用ウィンドウを温めておく仕掛け。
///
/// 既定が空のときは何もしない。棚卸しでは音楽サービスが PC に見当たらず、
/// 既定は未決定のままなので、ここで勝手に YouTube なり Spotify なりを
/// 温め始めることはしない。台帳が決まったら warm.set の1回で効く形にして
/// あり、先はディスクに残るので再起動のたびに言い直す必要も無い。
/// 消すのは warm.set に clear:true を渡すだけだ。
/// </summary>
public sealed class MediaWarmer
{
    readonly string _directory;
    readonly IWarmerHost _host;
    readonly object _lock = new();
    WarmTarget? _target;
    DateTimeOffset? _lastCheckedAt;
    WarmOutcome? _lastOutcome;

    public MediaWarmer(string directory, IWarmerHost host)
    {
        _directory = directory;
        _host = host;
        _target = Load();
    }

    string TargetPath => Path.Combine(_directory, "warm-target.json");

    public WarmTarget? Target { get { lock (_lock) return _target; } }

    /// <summary>
    /// 「触ってよい範囲」の門。定期確認は命令ではないので操作エンジンを
    /// 通らず、放っておくと範囲を入れた後もブラウザを開き続けてしまう。
    /// 統合側が同じ判定を差し込む。null なら制限なし。
    /// </summary>
    public Func<WarmTarget, bool>? Allowed { get; set; }

    WarmTarget? Load()
    {
        try
        {
            if (!File.Exists(TargetPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(TargetPath));
            return WarmTarget.FromArgs(new VerbArgs(doc.RootElement.Clone()));
        }
        catch
        {
            // 読めない先で勝手に何かを開く方が悪いので、未設定として始める
            return null;
        }
    }

    public void Set(WarmTarget? target)
    {
        lock (_lock)
        {
            _target = target;
            _lastCheckedAt = null;
            _lastOutcome = null;
        }

        try
        {
            Directory.CreateDirectory(_directory);
            if (target is null)
            {
                if (File.Exists(TargetPath)) File.Delete(TargetPath);
            }
            else
            {
                File.WriteAllText(TargetPath, VerbJson.Serialize(target.ToJson()));
            }
        }
        catch
        {
            // 残せなくても今の起動中は効く
        }
    }

    /// <summary>
    /// 定期ループから呼ぶ。未設定なら何もせず、間隔が来ていなければ何もしない。
    /// 起動直後の1回は間隔を待たない（_lastCheckedAt が空）。
    /// </summary>
    public async Task TickAsync(DateTimeOffset? now = null, CancellationToken token = default)
    {
        var at = now ?? DateTimeOffset.Now;
        WarmTarget? target;
        lock (_lock)
        {
            target = _target;
            if (target is null || Allowed?.Invoke(target) == false) return;
            if (_lastCheckedAt is { } last
                && at - last < TimeSpan.FromSeconds(target.CheckIntervalSec)) return;
            _lastCheckedAt = at;
        }

        try
        {
            var outcome = await _host.EnsureAsync(target, token).ConfigureAwait(false);
            lock (_lock) _lastOutcome = outcome;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_lock)
                _lastOutcome = new WarmOutcome(false, false,
                    new() { ["error"] = ex.Message }, new[] { "warm_failed" });
        }
    }

    public async Task<VerbResult> EnsureNowAsync(string verb, CancellationToken token)
    {
        var target = Target;
        if (target is null)
            return VerbResult.Success(verb, new()
            {
                ["configured"] = false,
                ["warmed"] = false,
                ["note"] = "温める先が未決定なので何も開いていません",
            });
        var outcome = await _host.EnsureAsync(target, token).ConfigureAwait(false);
        lock (_lock)
        {
            _lastCheckedAt = DateTimeOffset.Now;
            _lastOutcome = outcome;
        }

        return VerbResult.Success(verb, Describe(target, outcome), outcome.Degraded);
    }

    public VerbResult Status(string verb = "warm.status")
    {
        WarmTarget? target;
        WarmOutcome? last;
        DateTimeOffset? checkedAt;
        lock (_lock)
        {
            target = _target;
            last = _lastOutcome;
            checkedAt = _lastCheckedAt;
        }

        if (target is null)
            return VerbResult.Success(verb, new()
            {
                ["configured"] = false,
                ["warmed"] = false,
                ["note"] = "温める先が未決定なので何も開いていません",
            });
        // 状態を聞かれたら今の様子を見る。開くことはしない
        var current = _host.Check(target);
        var data = Describe(target, current);
        data["last_checked_at"] = checkedAt?.ToString("yyyy-MM-ddTHH:mm:sszzz");
        data["last_launched"] = last?.Launched;
        return VerbResult.Success(verb, data, current.Degraded);
    }

    static Dictionary<string, object?> Describe(WarmTarget target, WarmOutcome outcome)
    {
        var data = new Dictionary<string, object?>
        {
            ["configured"] = true,
            ["target"] = target.ToJson(),
            ["warmed"] = outcome.Present,
            ["launched"] = outcome.Launched,
        };
        foreach (var (key, value) in outcome.Data) data[key] = value;
        return data;
    }
}
