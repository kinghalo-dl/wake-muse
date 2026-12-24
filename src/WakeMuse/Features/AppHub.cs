using Microsoft.Web.WebView2.Core;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 見た目と機能の境目。見た目が機能に触れる口はここだけだ。
///
///   機能 → 見た目: <see cref="State"/>（状態）と <see cref="Changed"/>（描き直しの合図）
///   見た目 → 機能: ここに並ぶ操作
///
/// 機能の部品どうしは FeatureContext でつながっていて、ここからは
/// 見せない。見た目が中の部品へ手を伸ばすとコンパイルが通らない。
/// </summary>
public sealed class AppHub
{
    readonly FeatureContext _f;

    public AppHub(SettingsStore store, DefinitionsService defs, BridgeService bridge,
        RelayProcessService relay, IUiThread ui)
    {
        _f = new FeatureContext(store, defs, bridge, relay, ui);
        _f.Changed += part => Changed?.Invoke(part);
    }

    public AppState State => _f.State;

    /// <summary>声の状態だけ。描き続けるオーブが読む。</summary>
    public VoiceState Voice => _f.Voice.State;

    /// <summary>設定の値。読むだけにする。変えるときは操作の方を呼ぶ。</summary>
    public AppSettings Settings => _f.S;

    /// <summary>状態が変わった。画面のスレッドで、変えた側から同期で届く。</summary>
    public event Action<AppPart>? Changed;

    public void AttachWindow(IWindowPort window) => _f.Window = window;

    // ── 始まりと終わり ──
    /// <summary>
    /// 窓をつなぎ終えたところで呼ぶ。中継はアプリと一緒に起こす
    /// （サービス登録を利用者にさせない）。ブリッジは1秒ごとに試し直す
    /// ので、起動の数秒は待たなくてよい。
    /// </summary>
    /// <param name="ownWindow">自分の窓のハンドル。画面の操作の相手から外す。</param>
    public void Start(Func<IntPtr> ownWindow)
    {
        _f.TestPort.Start(_f.Listener);
        _f.Wake.Attach();
        _f.Relay.Start();
        _f.Bridge.Start(ownWindow);
    }

    /// <summary>合言葉の聞き取りを今の条件に合わせる。</summary>
    public void SyncWake() => _f.Wake.Sync();

    public async Task ShutDownAsync()
    {
        _f.Listener.Dispose(); _f.Bridge.Dispose();
        await _f.Relay.StopAsync();
    }

    // ── 左のチャットのページ ──
    public void AttachChatPage(CoreWebView2 core, Func<double> zoom)
    {
        _f.Chat.Attach(core, zoom);
        _f.Parking.Attach(core);
    }

    public void OpenFirstPage()
    {
        _f.Chat.GoHome();
        // 右の待機は左の初回読み込みと重ねない。秒数では決めない
        _f.Standby.HoldUntilLeftSettled();
    }

    /// <summary>タイトル帯のボタンからの手動の読み直し。左だけ。</summary>
    public void ReloadChatPage() => _f.Chat.ReloadPage();

    /// <summary>ログ用の短い名前。チャットのIDそのものは出さない。</summary>
    public string PageLabel(string? url) => _f.Parking.PageLabel(url);
    public Task<(bool Composer, bool Painted)?> ProbeChatPageAsync() => _f.Parking.ProbeAsync();

    // 起動で最初に出す絵。読み書きは画面のスレッドの外で行う
    public Task<RestoreFrame?> LoadStartupFrameAsync() => Task.Run(StartupFrameFile.Load);
    public void SaveStartupFrame(RestoreFrame frame) { if (frame.ForStartup) _ = Task.Run(() => StartupFrameFile.Save(frame)); }
    public void ForgetStartupFrame() => _ = Task.Run(StartupFrameFile.Delete);

    // ── 窓の出入り（窓が起きたことを知らせる。どう動くかは機能側が決める）──
    /// <summary>チャットを見るつもりの呼び出し。</summary>
    public void Summon(string source) => _f.Parking.Summon(source);
    public void NoteWindowShown(string source) => _f.Parking.OnShownExternally(source);
    public void NoteWindowHidden(string reason) => _f.Standby.Schedule(Standby.HiddenDelayMs, reason);

    // 前面へ来たら左へ追従し、外れたら少し置いて通話用へ。
    // 一瞬別の窓を触って戻る回で右が往復しないよう、外れた側の
    // 猶予の方が長い
    public void NoteWindowActivated() => _f.Standby.Schedule(Standby.FollowDelayMs, "activated");
    public void NoteWindowDeactivated()
    {
        if (!_f.Window.Hidden) _f.Standby.Schedule(Standby.BackgroundDelayMs, "background");
    }

    public void NoteSettingsClosed()
    {
        _f.Settings.WakeChanged();
        _f.Standby.Schedule(800, "settings");   // 通話用が変わった回に合わせる
    }

    // ── セッションと権限 ──
    public Task SetSessionAsync(bool on) => _f.Session.SetAsync(on);
    public void EmergencyStop() => _f.Bridge.RequestEmergencyStop();
    public void ToggleAdminMode()
    {
        if (_f.Bridge.AdminMode) _f.Bridge.RequestAdminModeStop();
        else _f.Bridge.RequestAdminModeStart();
    }

    // ── 通話 ──
    /// <summary>通話中なら終わらせ、そうでなければ始める。</summary>
    public void ToggleCall(string source) => _ = _f.Call.ToggleAsync(source);
    public void ToggleCallMute() => _ = _f.Call.ToggleMuteAsync();
    /// <summary>面の大きさが変わった。アバターを今の幅へ合わせ直す。</summary>
    public void RelayoutCall() { if (_f.Call.Active) _ = _f.Call.ScriptAsync("apply"); }
    public void PollCallLevels() => _ = _f.Voice.PollCallLevelsAsync();
    public void NoteWebViewMissing() => _f.SetVoiceStatus("WebView2 が見つかりません");

    // ── 音声入力とミュート ──
    public void TapDictation() => _f.Dictation.Tap();
    public void StopDictationWhenReady() => _f.Dictation.StopWhenReady();
    public void CancelDictation(DictationState from) => _ = _f.Dictation.CancelAsync(from);
    public void ToggleMute() => _f.Mute.Toggle();

    // ── 設定（保存のしかたは SettingsControl の説明を参照）──
    public void Edit(Action<AppSettings> change, bool save = true) => _f.Settings.Edit(change, save);
    public void SaveSettings() => _f.Settings.Save();
    public void MigrateBarColors(bool light) => _f.Settings.MigrateBarColors(light);
    public void SetHotkey(string text) => _f.Settings.SetHotkey(text);
    public void SetStartWithWindows(bool on) => _f.Settings.SetStartWithWindows(on);
    public void ApplyRelaySettings() => _f.Settings.ApplyRelay();
    public string ReadBridgePassword() => _f.Store.BridgePassword();
    public void SetBridgePassword(string password) => _f.Store.SetBridgePassword(password);
    public void SetWakeEnabled(bool on) => _f.Settings.SetWakeEnabled(on);
    public void SetMicrophone(string id) => _f.Settings.SetMicrophone(id);
    public void WakeSettingsChanged() => _f.Settings.WakeChanged();
    public Task<List<(string Name, string Id)>?> ListMicrophonesAsync() => _f.Settings.ListMicrophonesAsync();
    public Task<bool> UseCurrentChatForCallsAsync() => _f.Settings.UseCurrentChatForCallsAsync();
    public Task<bool> BackfillCallChatTitleAsync() => _f.Settings.BackfillCallChatTitleAsync();
    public IReadOnlyList<(string Process, string Title)> ListOpenWindows() => _f.Settings.ListOpenWindows();
}

/// <summary>
/// 機能の部品をつなぐ所。部品どうしはここを通して相手の公開メンバーだけを
/// 呼ぶ。相手の内部の値を直接書き換える形にはしない。
/// </summary>
internal sealed class FeatureContext
{
    public SettingsStore Store { get; }
    public DefinitionsService Defs { get; }
    public BridgeService Bridge { get; }
    public RelayProcessService Relay { get; }
    public IUiThread Ui { get; }
    public IWindowPort Window { get; set; } = null!;

    public SessionControl Session { get; }
    public ChatPage Chat { get; }
    public Composer Composer { get; }
    public SettingsControl Settings { get; }
    public MicTarget Mic { get; }
    public Dictation Dictation { get; }
    public MuteControl Mute { get; }
    public CallPage PrimaryPage { get; }
    public CallPage MirrorPage { get; }
    /// <summary>今の通話が使っている面。待機中は主の面を指す。</summary>
    public CallPage CallPage { get; private set; }
    public void SetActiveCallPage(CallPage page) => CallPage = page;
    public Standby Standby { get; }
    public ChatParking Parking { get; }
    public CallSession Call { get; }
    public CallVoice CallVoice { get; }
    public VoiceIndicator Voice { get; }
    public VoiceInject Inject { get; }
    public WakeCommand Command { get; }
    public WakeControl Wake { get; }
    public VoiceTestPort TestPort { get; }
    public LoadMeter Meter { get; }

    public bool CallBusy => Call.Busy;
    public bool VoiceCommandBusy => Command.Busy;

    /// <summary>合言葉のリスナー。マイクの選び方が「実際に掴んでいたデバイス」を読む。</summary>
    public WakeWordListener Listener => Wake.Listener;

    public FeatureContext(SettingsStore store, DefinitionsService defs, BridgeService bridge,
        RelayProcessService relay, IUiThread ui)
    {
        Store = store; Defs = defs; Bridge = bridge; Relay = relay; Ui = ui;
        Session = new SessionControl(this);
        Chat = new ChatPage(this);
        Composer = new Composer(this);
        Settings = new SettingsControl(this);
        Mic = new MicTarget(this);
        Dictation = new Dictation(this);
        Mute = new MuteControl(this);
        PrimaryPage = new CallPage(this);
        MirrorPage = new CallPage(this, mirror: true);
        CallPage = PrimaryPage;
        Standby = new Standby(this);
        Parking = new ChatParking(this);
        Call = new CallSession(this);
        CallVoice = new CallVoice(this);
        Voice = new VoiceIndicator(this);
        Call.AttachCallEnder();
        Inject = new VoiceInject(this);
        Command = new WakeCommand(this);
        Wake = new WakeControl(this);
        TestPort = new VoiceTestPort(this);
        Meter = new LoadMeter(this);
        // 積むだけにする。同期で待つと、裏のスレッドで中継を止めている
        // 最中の状態通知が、SessionEnding でその停止を Wait(30秒) して
        // いる画面のスレッドを待ち、お互いに30秒固まる。描き直しは
        // 今の状態を読み直すだけなので、通知の順序や「通知した瞬間の
        // 状態」には依存していない。何回か続けて積まれても、最後の
        // 1回が最新の状態で描く
        relay.Updated += () => ui.Post(Refresh);
        bridge.Updated += () => ui.Post(Refresh);
    }

    public AppSettings S => Store.Settings;

    public AppState State => new()
    {
        SessionOpen = Bridge.SessionOpen,
        PcOn = S.PcOn,
        AdminMode = Bridge.AdminMode,
        JobActive = Bridge.JobActive,
        BridgeStatus = Bridge.StatusText,
        RelayStatus = Relay.StatusText,
        StatusLine = StatusLine(),
        Muted = S.Muted,
        WakeEnabled = S.WakeEnabled,
        CallActive = Call.Active,
        CallStarting = Call.Starting,
        CallMuted = Call.Muted,
        CallPaneOpen = Call.PaneOpen,
        Voice = Voice.State,
        ChatCovered = Parking.Covered,
        ChatSettled = Chat.Settled,
        Dictation = Dictation.State,
        DictationSinceMs = Dictation.RecordingSinceMs,
    };

    string StatusLine() =>
        VoiceStatus.Length > 0 ? VoiceStatus
        // 終了ボタンが特定できずカード表示のままの回だけ、理由を1行出す
        : Call.Active && Call.CardFallback ? "公式の通話カードを表示しています"
        : Call.Active ? ""
        : Call.Starting ? "通話を始めています…"
        : Relay.ProblemText.Length > 0 ? Relay.ProblemText
        : Bridge.StatusText;

    public event Action<AppPart>? Changed;
    public void Raise(AppPart part) => Changed?.Invoke(part);
    public void Refresh() => Raise(AppPart.All);

    public event Action? WakeStateMayHaveChanged;
    public void NoteWakeState() => WakeStateMayHaveChanged?.Invoke();

    public static void LogCall(string stage, string detail = "") =>
        Log.Write("call " + stage + (detail.Length > 0 ? " " + detail : ""));

    /// <summary>声の経路が出す状態の1行。空なら他の状態が出る。</summary>
    public string VoiceStatus { get; set; } = "";
    public void SetVoiceStatus(string text) { VoiceStatus = text; Refresh(); }
}
