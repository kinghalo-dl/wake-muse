namespace WakeMuse.VoiceVerbs;

/// <summary>統合側だけが知っている旗。動詞の部品はセッションも通話も知らない。</summary>
/// <param name="PermissionLevel">設定値（2か3）。管理者モード中かどうかは AdminMode が別に言う。</param>
public sealed record SnapshotFlags(bool Call, bool AdminMode, bool Session,
    bool PcControl = true, int PermissionLevel = 2);

/// <summary>
/// 音声命令に添える状態。合言葉の瞬間に採取を始めるのが肝心で、録音と
/// 文字化には数秒かかるので、その間に集めておけば追加の待ち時間はゼロになる。
///
/// 中身はほとんどが既にメモリにあるものの読み出しだ。再生状態は SMTC の
/// 購読分、音量は5秒ごとの定期採取で温めてある分を読む。
/// 合言葉の瞬間に走るのは前面ウィンドウの取り直し1回（Win32 の呼び出し
/// 数回）と保持分のコピーだけになる。前面だけは取り直す。ハートビートの
/// 30秒では「これ」が指すものとしては古すぎるためだ。
///
/// 短く保つ。命令のたびに届くものなので、長くなるとチャットの記録が状態で
/// 埋まり、読みも遅くなる。ウィンドウ一覧やモニター構成は入れず、要るときは
/// window.list で聞く形にしてある。
/// </summary>
public sealed class ContextSnapshotService
{
    readonly IMediaSessions _media;
    readonly IAudioVolume _volume;
    readonly IWindowOps _windows;
    readonly Func<SnapshotFlags> _flags;
    readonly Func<IReadOnlySet<string>>? _disabledCategories;
    readonly object _lock = new();

    VolumeState? _heldVolume;
    DateTimeOffset? _heldAt;
    ContextSnapshot? _last;

    /// <param name="disabledCategories">
    /// 「触ってよい範囲」で切ってある動詞のカテゴリ。範囲がオフなら空。
    /// 設定の変更がその場で効くよう、出すたびに読む。
    /// </param>
    public ContextSnapshotService(IMediaSessions media, IAudioVolume volume,
        IWindowOps windows, Func<SnapshotFlags> flags,
        Func<IReadOnlySet<string>>? disabledCategories = null)
    {
        _media = media;
        _volume = volume;
        _windows = windows;
        _flags = flags;
        _disabledCategories = disabledCategories;
    }

    /// <summary>今切ってあるカテゴリ。範囲がオフなら空で、伏せる分も無い。</summary>
    public IReadOnlySet<string> DisabledCategories =>
        _disabledCategories?.Invoke() ?? new HashSet<string>();

    /// <summary>
    /// 外へ出す形。出口は全部ここを通すこと。スナップショットそのものの
    /// ToJson / ToLine を直接呼ぶと、今の設定を見ないまま値が出てしまう。
    /// </summary>
    public Dictionary<string, object?> Json(ContextSnapshot snapshot) =>
        snapshot.ToJson(DisabledCategories);

    public string Line(ContextSnapshot snapshot) => snapshot.ToLine(DisabledCategories);

    /// <summary>音量を温め直す。定期ループから5秒ごとに呼ぶ。</summary>
    public void RefreshHeld()
    {
        VolumeState? volume = null;
        try { volume = _volume.Get(); } catch { /* 出力デバイスが無い等。無いまま正直に返す */ }
        lock (_lock)
        {
            _heldVolume = volume;
            _heldAt = DateTimeOffset.Now;
        }
    }

    /// <summary>音量の動詞が動いた直後に保持分を合わせる。次の定期採取まで古い音量を添えないため。</summary>
    public void NoteVolume(VolumeState state)
    {
        lock (_lock) _heldVolume = state;
    }

    public ContextSnapshot? Last { get { lock (_lock) return _last; } }

    /// <summary>
    /// 採取。前面だけ取り直し、残りは保持分を読む。fresh のときは保持分も
    /// その場で取り直す（status の args.fresh 用）。
    /// </summary>
    public ContextSnapshot Capture(bool fresh = false, DateTimeOffset? now = null)
    {
        if (fresh || LastHeldAt() is null) RefreshHeld();
        ForegroundInfo? foreground = null;
        try { foreground = _windows.Foreground(); } catch { /* 前面が取れなければ null のまま */ }

        var sessions = _media.Sessions();
        // 「止めて」が指すのは鳴っているもの。現在のセッションが一時停止中で
        // 別のものが鳴っているなら、鳴っている方を添える
        var media = sessions.FirstOrDefault(s => s.State == "playing")
                    ?? sessions.FirstOrDefault(s => s.Current)
                    ?? sessions.FirstOrDefault();

        VolumeState? volume;
        lock (_lock)
        {
            volume = _heldVolume;
        }

        var flags = _flags();
        var snapshot = new ContextSnapshot(
            now ?? DateTimeOffset.Now, foreground, media, _media.UnavailableReason,
            volume, flags);
        lock (_lock) _last = snapshot;
        return snapshot;
    }

    DateTimeOffset? LastHeldAt() { lock (_lock) return _heldAt; }
}

public sealed record ContextSnapshot(
    DateTimeOffset At,
    ForegroundInfo? Foreground,
    MediaSessionInfo? Media,
    string? MediaUnavailable,
    VolumeState? Volume,
    SnapshotFlags Flags)
{
    /// <summary>
    /// status の戻り値と中継の context_json はこの形で同一にする。形が2つあると
    /// 読み方が2つ要る。切ってあるカテゴリの値はここで落ちて、落とした印が
    /// scope_redacted に残る。呼ぶ側は原則としてサービスの Json を使うこと。
    /// </summary>
    public Dictionary<string, object?> ToJson(IReadOnlySet<string>? disabled = null) =>
        ScopedValues.Redact(RawJson(), disabled);

    Dictionary<string, object?> RawJson() => new()
    {
        ["at"] = At.ToString("yyyy-MM-ddTHH:mm:sszzz"),
        ["foreground"] = Foreground?.ToJson(),
        // 無いことを明示する。「分からない」と「鳴っていない」は返事が変わる
        ["media"] = Media?.ToJson(),
        ["media_unavailable"] = MediaUnavailable,
        ["volume"] = Volume?.Volume,
        ["muted"] = Volume?.Muted,
        // モニターの役割（メイン／作業画面）は台帳の話なので、アプリは
        // デバイス名と矩形だけを返す。台帳の実測 rect と照らせば役割が決まる
        ["monitor_of_foreground"] = Foreground?.Monitor,
        ["foreground_rect"] = Foreground?.Rect?.ToJson(),
        ["call"] = Flags.Call,
        ["admin_mode"] = Flags.AdminMode,
        ["session"] = Flags.Session,
        ["pc_control"] = Flags.PcControl,
        ["permission_level"] = Flags.PermissionLevel,
    };

    /// <summary>
    /// コンポーザーへ添える読める1行。JSON にしないのは、本人が後でチャットを
    /// 見たときに意味が通るからで、構造で要る場面は media.now や中継の
    /// context_json から取れる。題名は長すぎると記録を埋めるので切る。
    /// </summary>
    public string ToLine(IReadOnlySet<string>? disabled = null)
    {
        // 切ってある分は黙って消さず「範囲外」と書く。消えるだけだと、
        // 取れなかったのか切ってあるのかが読み手に分からない
        var statusOff = ScopedValues.IsOff(disabled, ScopedValues.Status);
        var parts = new List<string> { At.ToString("HH:mm") };
        if (statusOff)
            parts.Add("前面=範囲外");
        else if (Foreground is { } fg && (fg.Title.Length > 0 || fg.Process is not null))
            parts.Add($"前面={fg.Process ?? "?"}「{Short(fg.Title, 60)}」");
        if (ScopedValues.IsOff(disabled, ScopedValues.Media))
        {
            parts.Add("再生=範囲外");
        }
        else if (Media is { } media)
        {
            var state = media.State switch
            {
                "playing" => "再生中",
                "paused" => "一時停止",
                "stopped" => "停止",
                _ => media.State,
            };
            var title = Short(media.Title ?? "", 60);
            parts.Add(title.Length > 0 ? $"{state}=「{title}」({media.App})" : $"{state}=({media.App})");
        }
        else
        {
            parts.Add(MediaUnavailable is null ? "再生=なし" : "再生=不明");
        }

        if (ScopedValues.IsOff(disabled, ScopedValues.Volume))
            parts.Add("音量=範囲外");
        else if (Volume is { } volume)
            parts.Add(volume.Muted ? $"音量{volume.Volume}(消音)" : $"音量{volume.Volume}");
        if (Flags.Call) parts.Add("通話中");
        if (Flags.AdminMode) parts.Add("管理者モード");
        return "[状態 " + string.Join(" ", parts) + "]";
    }

    static string Short(string text, int max)
    {
        var one = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= max ? one : one[..max] + "…";
    }

    /// <summary>発話へ印と状態を添えた本文。印は判定の合図であって権限ではない。</summary>
    public static string Annotate(string utterance, ContextSnapshot? snapshot,
        IReadOnlySet<string>? disabled = null)
    {
        var text = utterance.Trim();
        if (text.StartsWith("[音声命令]", StringComparison.Ordinal)) return text;
        return snapshot is null
            ? "[音声命令] " + text
            : "[音声命令] " + text + "\n" + snapshot.ToLine(disabled);
    }
}
