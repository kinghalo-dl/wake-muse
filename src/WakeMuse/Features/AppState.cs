using Microsoft.Web.WebView2.Core;
using WakeMuse.Core;

namespace WakeMuse.Features;

/// <summary>
/// 機能側が見た目側へ渡す状態。型はここ1つだけで、見た目はこれを読んで
/// 描く。読んだ時点の写しなので、書き換えても機能には届かない。
/// 値を変えるのは AppHub の操作だけだ。
/// </summary>
public sealed record AppState
{
    // ── セッションと権限 ──
    /// <summary>セッションが開いているか。PC操作と中継も同時に動く。</summary>
    public bool SessionOpen { get; init; }
    public bool PcOn { get; init; }
    public bool AdminMode { get; init; }
    /// <summary>ジョブが動いているか待っている。緊急停止を出す合図。</summary>
    public bool JobActive { get; init; }
    /// <summary>接続の状態（設定画面に出す1行）。</summary>
    public string BridgeStatus { get; init; } = "";
    public string RelayStatus { get; init; } = "";

    // ── タイトル帯に出す状態の1行。文は機能側が組み立てる ──
    public string StatusLine { get; init; } = "";

    // ── ミュートと通話 ──
    /// <summary>アプリ側のミュート（合言葉の取得を止めている）。</summary>
    public bool Muted { get; init; }
    public bool WakeEnabled { get; init; }
    public bool CallActive { get; init; }
    public bool CallStarting { get; init; }
    public bool CallBusy => CallActive || CallStarting;
    /// <summary>公式側のミュート。読めない回は null。</summary>
    public bool? CallMuted { get; init; }
    /// <summary>通話の面を出しているか。割り振りと動きは見た目が決める。</summary>
    public bool CallPaneOpen { get; init; }

    // ── 声 ──
    public VoiceState Voice { get; init; } = new();

    // ── 左のページ ──
    /// <summary>移動の途中で覆いが掛かっている。この間のページは絵として使えない。</summary>
    public bool ChatCovered { get; init; }
    /// <summary>
    /// ページが描けて落ち着いている。遷移中、読み直しの待ち、失敗のページの
    /// 間は false で、この間のページは位置も色も読む相手にならない。
    /// </summary>
    public bool ChatSettled { get; init; }

    // ── 音声入力 ──
    public DictationState Dictation { get; init; }
    /// <summary>録音が始まった時刻（Environment.TickCount64）。経過の表示に使う。</summary>
    public long DictationSinceMs { get; init; }
}

/// <summary>
/// 声の状態。オーブは毎秒25回描き直すので、ここだけは AppHub.Voice から
/// 単独でも読める。全体を組み立てるとジョブの一覧まで調べることになる。
/// </summary>
public sealed record VoiceState
{
    public VoiceVisualState State { get; init; }
    /// <summary>合言葉を拾った瞬間の瞬き（1→0）。</summary>
    public double Flash { get; init; }
    /// <summary>今の声の大きさ（0〜1）。均すのは見た目の仕事。</summary>
    public double Level { get; init; }
    public bool CallActive { get; init; }
}

/// <summary>何が変わったか。見た目はその分だけ描き直す。</summary>
public enum AppPart
{
    /// <summary>バー全体。迷ったらこれ。</summary>
    All,
    /// <summary>音声入力のボタンだけ。</summary>
    Dictation,
    /// <summary>オーブと枠の光だけ。</summary>
    Voice,
    /// <summary>通話の面の開け閉め。</summary>
    CallPane,
    /// <summary>左のページが落ち着いたか、動き始めた。</summary>
    ChatPage,
    /// <summary>合言葉を聞いているかどうか。トレイの印が見る。</summary>
    Listening,
}

/// <summary>
/// 機能が窓へ頼めること。機能側が決めて、窓（MainWindow）が実装する。
/// 機能は窓の型を知らず、この形だけを知っている。
/// </summary>
public interface IWindowPort
{
    /// <summary>窓が出ていて前面にあるか。「今見ている」の判定はこれだけ。</summary>
    bool InFront { get; }

    /// <summary>トレイにしまってあるか、最小化されているか。</summary>
    bool Hidden { get; }

    /// <summary>左が落ち着いたところで、復帰のときに出す静止画を撮っておく。</summary>
    void ScheduleFrameCapture(string reason, int delayMs = 2200);
    Task CaptureFrameAsync(string reason, bool allowHidden = false);
    /// <summary>そのページの静止画があれば出す。消すのは窓が決める。</summary>
    void ShowFrame(string url, string source);

    /// <summary>通話の面へ、行き先ページの静止画を出すよう頼む。絵が
    /// 無い・寸法が合わない回は false で、覆いのベタのまま進む。</summary>
    bool ShowCallFrame(string url);
    /// <summary>通話の静止画が実際に出た時刻（TickCount64）。出ていない回は 0。</summary>
    long CallFrameShownAt { get; }
    /// <summary>通話の静止画を下ろす。</summary>
    void HideCallFrame(string reason);

    /// <summary>窓を出して前面へ持ってくる。</summary>
    void ShowInFront();
    void HideToTray();

    /// <summary>初回の案内が出ているか。出ている間の合言葉は通話を始めない。</summary>
    bool FirstRunVisible { get; }
    void FinishFirstRun();

    /// <summary>右の通話専用の枠を作って中身を返す。作れない回は null。
    /// mirror は「今見ているチャット」の温かいコピーの面。</summary>
    Task<CoreWebView2?> CreateCallPageAsync(bool mirror);

    /// <summary>右の面に出すページを切り替える（主か、コピーか）。
    /// 通話の開始で選び、終わりで主へ戻す。</summary>
    void SetCallPaneActive(bool mirror);

    /// <summary>右列の今の幅。待機中の計測用で、割り振りは変えない。</summary>
    double CallColumnWidth { get; }
}
