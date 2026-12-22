namespace WakeMuse.VoiceVerbs.Windows;

/// <summary>
/// 動詞の部品を組み立てて、温めておく分を裏で回す係。統合側がやるのは、
/// 旗（通話中・管理者・セッション）の渡し方と、
/// 中継への書き方と、合言葉・送信の瞬間にここを呼ぶことだけになる。
///
/// 裏で回るのは3つで、どれも UI スレッドには乗せない。
/// 音量は5秒ごと、天気は30分ごと（起動直後にも1回）、
/// 温めは先が決まっているときだけその間隔で見る。
/// </summary>
public sealed class VoiceServicesRuntime : IDisposable
{
    readonly SmtcMediaSessions _media = new();
    readonly CancellationTokenSource _cts = new();
    readonly Action<string>? _log;
    Task? _loop;
    bool _started;

    public VerbDispatcher Dispatcher { get; }
    public ContextSnapshotService Snapshot { get; }
    public WeatherCache Weather { get; }
    public MediaWarmer Warmer { get; }
    readonly Win32WindowOps _windows;
    public IReadOnlyList<MonitorInfo> Monitors() => _windows.Monitors();

    /// <param name="dataDirectory">天気キャッシュと温める先と endpointing.json の置き場。</param>
    /// <param name="initialWeather">台帳の地点。args で渡された地点が来たらそちらを覚える。</param>
    /// <param name="flags">通話中・管理者モード・セッション。統合側だけが知っている。</param>
    public VoiceServicesRuntime(string dataDirectory, WeatherLocation initialWeather,
        Func<SnapshotFlags> flags,
        Action<string>? log = null,
        Func<IReadOnlySet<string>>? disabledCategories = null,
        ICallControl? callControl = null)
    {
        _log = log;
        var windows = _windows = new Win32WindowOps();
        var volume = new CoreAudioVolume();
        Snapshot = new ContextSnapshotService(_media, volume, windows, flags, disabledCategories);
        Weather = new WeatherCache(dataDirectory, initialWeather);
        Warmer = new MediaWarmer(dataDirectory, windows);
        Dispatcher = new VerbDispatcher(
            new VerbServices(_media, volume, windows, Snapshot, Weather, Warmer, dataDirectory,
                callControl));
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = _media.StartAsync();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    async Task LoopAsync(CancellationToken token)
    {
        // 起動直後に1回ずつ。天気はキャッシュが新しければ取りに行かない
        try
        {
            Snapshot.RefreshHeld();
            if (Weather.IsStale()) await Weather.RefreshAsync(token).ConfigureAwait(false);
            await Warmer.TickAsync(token: token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { _log?.Invoke("voice startup refresh failed: " + ex.Message); }

        var lastWeather = DateTimeOffset.Now;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                Snapshot.RefreshHeld();
                if (DateTimeOffset.Now - lastWeather >= WeatherCache.RefreshInterval
                    || Weather.FetchedAt is null && DateTimeOffset.Now - lastWeather > TimeSpan.FromMinutes(2))
                {
                    // まだ1回も取れていない間は、30分待たずに2分ごとに見に行く
                    lastWeather = DateTimeOffset.Now;
                    await Weather.RefreshAsync(token).ConfigureAwait(false);
                }

                await Warmer.TickAsync(token: token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 裏の採取が転んでも、動詞そのものは保持分で答えられる
                _log?.Invoke("voice refresh failed: " + ex.Message);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _media.Dispose();
        _cts.Dispose();
    }
}
