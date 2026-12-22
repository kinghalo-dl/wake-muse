using System.Runtime.InteropServices;
using Windows.Media.Control;

namespace WakeMuse.VoiceVerbs.Windows;

/// <summary>
/// Windows の SMTC（GlobalSystemMediaTransportControls）で再生状態と曲名を
/// 保持し、再生・一時停止・次・前を確定操作にする。ブラウザの YouTube も
/// Spotify もメディアプレーヤーも同じ口で扱えるので、サービスごとの実装は
/// 要らない。シェルのメディアキーでは曲名も成否も分からず、「再生して」が
/// トグルで鳴っていたら止まってしまう。ここがアプリ側に置く一番の理由だ。
///
/// セッション管理は起動時に1回作って保持し、SessionsChanged と各
/// セッションの MediaPropertiesChanged / PlaybackInfoChanged /
/// TimelinePropertiesChanged を購読して、最新の状態をメモリに置いておく。
/// 命令のたびに問い合わせるとそこが遅延になる。スナップショットも
/// この保持分を読むだけだ。
///
/// 注意: 実機ではまだ確かめていない。ブラウザによって曲名がタブ名そのまま
/// だったり、PotPlayer のように SMTC へ出てこないプレーヤーもある。
/// 出てこない分は「鳴っていない」ではなく、セッションが無いとして返る。
/// </summary>
public sealed class SmtcMediaSessions : IMediaSessions, IDisposable
{
    sealed class Entry
    {
        public required GlobalSystemMediaTransportControlsSession Session;
        public string? Title;
        public string? Artist;
        public string? Album;
        public string State = "unknown";
        public double? PositionSec;
        public double? DurationSec;
        public DateTimeOffset TimelineAt;
        public bool Subscribed;
    }

    readonly object _lock = new();
    readonly List<Entry> _entries = new();
    GlobalSystemMediaTransportControlsSessionManager? _manager;
    string? _unavailable = "SMTC のセッション管理をまだ用意できていません";
    bool _disposed;

    public string? UnavailableReason { get { lock (_lock) return _unavailable; } }

    /// <summary>起動時に1回呼ぶ。失敗してもアプリは止めず、理由を保持して動詞の戻り値に出す。</summary>
    public async Task StartAsync()
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            lock (_lock)
            {
                _manager = manager;
                _unavailable = null;
            }

            manager.SessionsChanged += (_, _) => _ = RefreshSessionsAsync();
            manager.CurrentSessionChanged += (_, _) => _ = RefreshSessionsAsync();
            await RefreshSessionsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_lock) _unavailable = "SMTC を使えません: " + ex.Message;
        }
    }

    async Task RefreshSessionsAsync()
    {
        GlobalSystemMediaTransportControlsSessionManager? manager;
        lock (_lock) manager = _manager;
        if (manager is null || _disposed) return;
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try
        {
            sessions = manager.GetSessions();
        }
        catch (Exception ex)
        {
            lock (_lock) _unavailable = "SMTC のセッション列挙に失敗しました: " + ex.Message;
            return;
        }

        List<Entry> fresh;
        lock (_lock)
        {
            _unavailable = null;
            // 同じセッションオブジェクトの保持分は引き継ぐ。毎回捨てると
            // 曲名が一瞬空になり、その瞬間のスナップショットが痩せる
            fresh = sessions.Select(session =>
                _entries.FirstOrDefault(e => ReferenceEquals(e.Session, session))
                ?? new Entry { Session = session }).ToList();
            _entries.Clear();
            _entries.AddRange(fresh);
        }

        foreach (var entry in fresh)
        {
            Subscribe(entry);
            await RefreshEntryAsync(entry).ConfigureAwait(false);
        }
    }

    void Subscribe(Entry entry)
    {
        lock (_lock)
        {
            if (entry.Subscribed) return;
            entry.Subscribed = true;
        }

        try
        {
            entry.Session.MediaPropertiesChanged += (_, _) => _ = RefreshEntryAsync(entry);
            entry.Session.PlaybackInfoChanged += (_, _) => RefreshPlayback(entry);
            entry.Session.TimelinePropertiesChanged += (_, _) => RefreshPlayback(entry);
        }
        catch
        {
            // 購読できないセッションは、操作の直後の取り直しで受ける
        }
    }

    async Task RefreshEntryAsync(Entry entry)
    {
        try
        {
            var properties = await entry.Session.TryGetMediaPropertiesAsync();
            lock (_lock)
            {
                entry.Title = Empty(properties?.Title);
                entry.Artist = Empty(properties?.Artist);
                entry.Album = Empty(properties?.AlbumTitle);
            }
        }
        catch
        {
            // 曲名が取れないセッションは曲名なしのまま。推測で埋めない
        }

        RefreshPlayback(entry);
    }

    void RefreshPlayback(Entry entry)
    {
        try
        {
            var info = entry.Session.GetPlaybackInfo();
            var timeline = entry.Session.GetTimelineProperties();
            lock (_lock)
            {
                entry.State = info?.PlaybackStatus switch
                {
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => "playing",
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => "paused",
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => "stopped",
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed => "closed",
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened => "opened",
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing => "changing",
                    _ => "unknown",
                };
                if (timeline is not null)
                {
                    entry.PositionSec = (timeline.Position - timeline.StartTime).TotalSeconds;
                    var duration = (timeline.EndTime - timeline.StartTime).TotalSeconds;
                    entry.DurationSec = duration > 0 ? duration : null;
                    entry.TimelineAt = timeline.LastUpdatedTime;
                }
            }
        }
        catch
        {
            // 消えたセッション。次の SessionsChanged で表から落ちる
        }
    }

    static string? Empty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    MediaSessionInfo Describe(Entry entry, GlobalSystemMediaTransportControlsSession? current)
    {
        var position = entry.PositionSec;
        // 再生中の位置は最後の通知から進んでいる。通知の時刻からの経過を
        // 足しておかないと、「今どこ」が数十秒古いまま返る
        if (position is { } p && entry.State == "playing" && entry.TimelineAt != default)
        {
            p += (DateTimeOffset.Now - entry.TimelineAt).TotalSeconds;
            position = entry.DurationSec is { } d ? Math.Clamp(p, 0, d) : Math.Max(0, p);
        }

        string app;
        try { app = entry.Session.SourceAppUserModelId ?? "?"; }
        catch { app = "?"; }
        return new MediaSessionInfo(app, entry.Title, entry.Artist, entry.Album,
            entry.State, position, entry.DurationSec,
            current is not null && ReferenceEquals(entry.Session, current));
    }

    GlobalSystemMediaTransportControlsSession? Current()
    {
        try { lock (_lock) return _manager?.GetCurrentSession(); }
        catch { return null; }
    }

    public IReadOnlyList<MediaSessionInfo> Sessions()
    {
        var current = Current();
        lock (_lock) return _entries.Select(e => Describe(e, current)).ToList();
    }

    Entry? Pick(string? session)
    {
        var current = Current();
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(session))
            {
                // 台帳や Muse が渡すのはアプリ名の断片のことが多い
                // （chrome / Spotify）。SourceAppUserModelId への部分一致で受ける
                return _entries.FirstOrDefault(e =>
                    Describe(e, current).App.Contains(session, StringComparison.OrdinalIgnoreCase));
            }

            // 省略時は現在のセッション。ただし現在が一時停止中で別のものが
            // 鳴っているなら、「止めて」が指すのは鳴っている方だ
            return _entries.FirstOrDefault(e => e.State == "playing")
                   ?? _entries.FirstOrDefault(e => current is not null && ReferenceEquals(e.Session, current))
                   ?? _entries.FirstOrDefault();
        }
    }

    public async Task<MediaControlOutcome> ControlAsync(string action, string? session,
        double? seekSec, double? deltaSec, CancellationToken token)
    {
        var entry = Pick(session);
        if (entry is null)
            return new MediaControlOutcome(false, false, null, null, Array.Empty<string>());

        var current = Current();
        MediaSessionInfo before;
        lock (_lock) before = Describe(entry, current);
        var degraded = new List<string>();
        var controls = TryControls(entry);
        bool accepted;
        try
        {
            accepted = action switch
            {
                "play" => await entry.Session.TryPlayAsync(),
                "pause" => await entry.Session.TryPauseAsync(),
                // YouTube 等は stop を出していないことがある。止めたいのに
                // unsupported で帰すより、一時停止してその旨を申告する方が
                // 本人の意図に合う。止まっていないものを止まったとは書かない
                "stop" => controls is { IsStopEnabled: true }
                    ? await entry.Session.TryStopAsync()
                    : await PauseInsteadAsync(entry, degraded),
                "next" => await entry.Session.TrySkipNextAsync(),
                "prev" => await entry.Session.TrySkipPreviousAsync(),
                "seek" => await SeekAsync(entry, before, seekSec, deltaSec),
                _ => false,
            };
        }
        catch (Exception ex)
        {
            return new MediaControlOutcome(true, false, before, before, degraded,
                $"{before.App} への {action} が失敗しました: {ex.Message}");
        }

        if (accepted && action is "next" or "prev")
        {
            // 操作の直後だと曲名がまだ古いことがある。待つのはここだけで、
            // 変わらなければ古い題名と title_may_be_stale を返す
            var deadline = DateTimeOffset.Now + TimeSpan.FromMilliseconds(800);
            while (DateTimeOffset.Now < deadline)
            {
                await RefreshEntryAsync(entry).ConfigureAwait(false);
                string? title;
                lock (_lock) title = entry.Title;
                if (!string.Equals(title, before.Title, StringComparison.Ordinal)) break;
                await Task.Delay(80, token).ConfigureAwait(false);
            }

            lock (_lock)
            {
                if (string.Equals(entry.Title, before.Title, StringComparison.Ordinal))
                    degraded.Add("title_may_be_stale");
            }
        }
        else
        {
            // 待たずに、その場で1回だけ取り直す
            await RefreshEntryAsync(entry).ConfigureAwait(false);
        }

        MediaSessionInfo after;
        lock (_lock) after = Describe(entry, Current());
        if (after.Title is null) degraded.Add("title_unavailable");
        return new MediaControlOutcome(true, accepted, before, after, degraded,
            accepted ? null : $"{before.App} が {action} を受け付けませんでした"
                + (controls is null ? "" : $"（対応: {DescribeControls(controls)}）"));
    }

    async Task<bool> PauseInsteadAsync(Entry entry, List<string> degraded)
    {
        degraded.Add("stop_unsupported_paused_instead");
        return await entry.Session.TryPauseAsync();
    }

    static async Task<bool> SeekAsync(Entry entry, MediaSessionInfo before,
        double? seekSec, double? deltaSec)
    {
        var target = seekSec ?? (before.PositionSec ?? 0) + (deltaSec ?? 0);
        if (before.DurationSec is { } duration) target = Math.Clamp(target, 0, duration);
        else target = Math.Max(0, target);
        var timeline = entry.Session.GetTimelineProperties();
        var start = timeline?.StartTime ?? TimeSpan.Zero;
        return await entry.Session.TryChangePlaybackPositionAsync(
            (start + TimeSpan.FromSeconds(target)).Ticks);
    }

    static GlobalSystemMediaTransportControlsSessionPlaybackControls? TryControls(Entry entry)
    {
        try { return entry.Session.GetPlaybackInfo()?.Controls; }
        catch { return null; }
    }

    static string DescribeControls(GlobalSystemMediaTransportControlsSessionPlaybackControls c)
    {
        var parts = new List<string>();
        if (c.IsPlayEnabled) parts.Add("play");
        if (c.IsPauseEnabled) parts.Add("pause");
        if (c.IsStopEnabled) parts.Add("stop");
        if (c.IsNextEnabled) parts.Add("next");
        if (c.IsPreviousEnabled) parts.Add("prev");
        if (c.IsPlaybackPositionEnabled) parts.Add("seek");
        return parts.Count == 0 ? "なし" : string.Join("/", parts);
    }

    [DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    public bool SendMediaKey(string action)
    {
        var vk = action switch
        {
            "stop" => (byte)0xB2,
            "play" or "pause" => (byte)0xB3,   // トグル。だから明示指定のときだけ
            "next" => (byte)0xB0,
            "prev" => (byte)0xB1,
            _ => (byte)0,
        };
        if (vk == 0) return false;
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            _entries.Clear();
            _manager = null;
        }
    }
}
