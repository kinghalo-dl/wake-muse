using System.IO;
using WakeMuse.Core;
using WakeMuse.VoiceVerbs;
using WakeMuse.VoiceVerbs.Windows;

namespace WakeMuse.Services;

/// <summary>
/// 音声動詞の部品とアプリの配線。動詞の中身は VoiceVerbs /
/// VoiceVerbs.Windows にあって WPF も中継も知らないので、ここで渡すのは
/// 旗（通話中・管理者）と、中継への書き方と、設定だけになる。
///
/// 状態の届け方は2本立てにしてある。主経路は発話へ [音声命令] の印と
/// [状態 ...] の1行を添える形で、並行して中継の muse_session へも常に
/// 書く。通話の発話はコンポーザーを通らないため、合言葉の経路では
/// 中継の方が本命になる。
/// </summary>
public static class VoiceRuntime
{
    static readonly object Lock = new();
    static VoiceServicesRuntime? _services;
    static Func<SnapshotFlags>? _bridgeFlags;
    static Func<ContextSnapshot, Task>? _relayWriter;
    static Func<IReadOnlySet<string>>? _disabledCategories;
    static ContextSnapshot? _pending;
    static bool _contextEnabled = true;
    static bool _composerEnabled = true;
    static WeatherLocation _initialWeather = new("", 0, 0);

    /// <summary>通話中か。窓が通話の開始・終了で合わせる。</summary>
    public static bool CallActive { get; set; }

    public static bool ComposerEnabled => _contextEnabled && _composerEnabled;

    /// <summary>天気キャッシュと無音判定の設定の置き場。</summary>
    public static string DataDirectory => Path.Combine(AppPaths.Root, "voice");

    static readonly EndpointingConfigLoader EndpointingLoader = new(DataDirectory);
    static readonly WakeSensitivityConfigLoader SensitivityLoader = new(DataDirectory);

    /// <summary>
    /// 言い終わりの判定の設定。発話のたびに更新時刻を見て読み直すので、
    /// 「もっと待って」と言った直後の一言から効く。ファイルが無ければ既定値。
    /// </summary>
    public static EndpointingConfig Endpointing() => EndpointingLoader.Current();

    /// <summary>合言葉の感度。wake-sensitivity.json（voice.sensitivity で会話から変える）が正本。</summary>
    public static WakeSensitivityConfig Sensitivity() => SensitivityLoader.Current();

    public static VoiceServicesRuntime Services
    {
        get
        {
            lock (Lock)
            {
                if (_services is not null) return _services;
                _services = new VoiceServicesRuntime(DataDirectory, _initialWeather, Flags,
                    log: m => Log.Write("voice " + m),
                    // 部品はブリッジの登録より先に作られることがあるので、
                    // 設定そのものではなく「今の設定を読む口」を渡す
                    disabledCategories: () => _disabledCategories?.Invoke() ?? new HashSet<string>(),
                    callControl: CallControl);
                _services.Start();
                return _services;
            }
        }
    }

    static SnapshotFlags Flags()
    {
        var bridge = _bridgeFlags?.Invoke() ?? new SnapshotFlags(false, false, false);
        return bridge with { Call = CallActive };
    }

    /// <summary>ブリッジが自分の旗と中継への書き方を登録する。</summary>
    public static void AttachBridge(Func<SnapshotFlags> flags, Func<ContextSnapshot, Task> relayWriter,
        Func<IReadOnlySet<string>>? disabledCategories = null)
    {
        _bridgeFlags = flags;
        _relayWriter = relayWriter;
        _disabledCategories = disabledCategories;
        _ = Services;   // SMTC の購読と定期採取はブリッジの開始に合わせて温め始める
    }

    /// <summary>設定の反映。何度呼んでも同じ結果になる。</summary>
    public static void ApplySettings(AppSettings s)
    {
        // 状態（前面の題名を含む）は常に送る（2026-12-22 作者）。
        // 状態確認は前面を指すときに要る物で、題名が無いと対象を
        // 特定できず、切る意味が薄いため。設定項目は廃止した
        _contextEnabled = true;
        _composerEnabled = s.VoiceContextComposer;
        if (s.WeatherLatitude is { } lat && s.WeatherLongitude is { } lon)
        {
            var place = new WeatherLocation(s.WeatherPlace, lat, lon);
            lock (Lock)
            {
                if (_services is null) { _initialWeather = place; }
                else _ = _services.Weather.NoteLocationAsync(place);
            }
        }
        // 音声ウィンドウは入れない。門は表のPC操作トグルで、発話からの
        // 経過で動詞を落とすと、文字で頼まれた用事や遅れて来た手順まで落ちる
    }

    /// <summary>
    /// 合言葉の瞬間、または録音の開始に呼ぶ。前面だけ取り直して保持分を
    /// 写すだけなので数ミリ秒で済み、録音と文字化の間に終わる。
    /// 中継へもその場で書く（送る瞬間まで待つと、通話の発話には間に合わない）。
    /// </summary>
    public static ContextSnapshot? CaptureForVoice(string source)
    {
        if (!_contextEnabled) return null;
        try
        {
            var snapshot = Services.Snapshot.Capture();
            lock (Lock) _pending = snapshot;
            // 状態そのものはログに書かない。前面の題名が見ている動画や
            // 開いているファイルの名前そのものだからだ。切ってあるカテゴリは
            // 有無すら書かない
            var off = Services.Snapshot.DisabledCategories;
            Log.Write($"voice context captured source={source}"
                      + (off.Contains(ScopedValues.Media) ? " media=範囲外"
                          : $" media={(snapshot.Media is null ? "none" : snapshot.Media.State)}")
                      + (off.Contains(ScopedValues.Status) ? " status=範囲外"
                          : " status=ok"));
            if (_relayWriter is { } writer) _ = writer(snapshot);
            return snapshot;
        }
        catch (Exception ex)
        {
            Log.Write("voice context capture failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 発話を送る直前に添える状態。録音の開始で取った分があればそれを使い、
    /// 2分以上前なら取り直す。古い状態を「今の状態」として添える方が悪い。
    /// </summary>
    public static ContextSnapshot? PendingForSend()
    {
        if (!_contextEnabled) return null;
        ContextSnapshot? pending;
        lock (Lock) pending = _pending;
        return pending is not null && DateTimeOffset.Now - pending.At <= TimeSpan.FromMinutes(2)
            ? pending
            : CaptureForVoice("send");
    }

    /// <summary>発話を送った瞬間。添えた状態を次へ持ち越さない。</summary>
    public static void NoteUtteranceSent(string source)
    {
        _ = source;
        lock (Lock) _pending = null;
    }

    /// <summary>通話の開始・終了。</summary>
    public static void NoteCallState(bool active)
    {
        if (CallActive == active) return;
        CallActive = active;
        if (!active) NoteUtteranceSent("call-ended");
    }

    // ── 通話を終わらせる道具（call.end） ─────────────────────────────────
    // 終わらせるかどうかと、いつ終わらせるかの判断は通話の中の Muse が
    // する。アプリは道具が叩かれたら、窓の終了の口（手動で切るのと同じ
    // 出口）を呼ぶだけだ。アプリ側が動詞の結果と無音から「用事が済んだか」
    // を推測して切る形（旧 CommandCallTracker）は、経路のどこかで途切れる
    // と永遠に切れなかったので外した（2026-12-22 作者の決定）。

    static Func<Task>? _callEnder;

    /// <summary>窓が自前の終了の口を登録する。</summary>
    public static void AttachCallEnder(Func<Task> ender) => _callEnder = ender;

    /// <summary>動詞の口。VerbServices へ渡す実体はこれ1つだけ。</summary>
    static readonly ICallControl CallControl = new CallControlAdapter();

    sealed class CallControlAdapter : ICallControl
    {
        public bool CallActive => VoiceRuntime.CallActive;
        public Task<bool> EndCallAsync() => EndCallFromVerbAsync();
    }

    /// <summary>
    /// call.end が叩かれた。判定は挟まない。通話が無ければ false、
    /// 終了の口が通れば true。窓側の成否は窓のログ（call end (verb): …）に残る。
    /// </summary>
    public static async Task<bool> EndCallFromVerbAsync()
    {
        if (!CallActive)
        {
            Log.Write("call.end: no active call");
            return false;
        }
        if (_callEnder is not { } ender)
        {
            Log.Write("call.end: ender not attached");
            return false;
        }
        Log.Write("call.end: verb received, ending call");
        await ender().ConfigureAwait(false);
        Log.Write("call.end: ender completed");
        return true;
    }
}
