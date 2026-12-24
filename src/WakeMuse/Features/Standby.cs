using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 右の面が待機するチャットを合わせ続ける分（2026-12-22 作者案）。
/// 見えている間は左に触らない。隠れた回だけ、左も通話用へ移しておく
/// （ChatParking.cs）。通話の文字起こしが左に出るためだ。
///
/// 窓を前面で見ている回は左のチャットへ追従する。ただし左の切り替えの
/// 瞬間に右の読み込みを重ねると、切り替え自体が重くなる。だから左が
/// 落ち着いてから少し置いて移り、短い間に何回も切り替えられた回は
/// タイマーが毎回やり直しになるので最後の1つだけに移る。追従が
/// 間に合っていない回に通話を押されたら、その回だけ覆いの下で遷移を
/// 待つ（動きの見た目は同じ）。
///
/// 隠れた回と前面から外れた回は通話用へ移す。合言葉は通話用で始まる
/// 決まりだからだ。前面から外れた瞬間には移さない。別の窓を一瞬
/// 触って戻るたびに右が読み直す形にすると、追従と通話用の間で
/// 読み込みが往復する。少し置いて、まだ前面に無ければ移す。
///
/// 待機したままの右は寝かせない。TrySuspendAsync 自体は成功して
/// 起こすのも一瞬だったが、寝かせたページで始めた通話は2回とも
/// 映像が来ず、白い公式カードのまま終了ボタンも特定できなかった
/// （2026-12-22 実機）。メモリより、通話が立つことの方が大事だ。
///
/// 面は2枚ある（2026-12-23）。主の面は今までどおり通話用（未設定なら
/// 左へ追従）で待機し、コピーの面は通話用の設定にかかわらず左の
/// チャットへ追従する。ボタンで今のページから始める回は、コピーが
/// 読み込み済みならそちらで受けて、遷移とボタンの有効化の待ちを
/// 両方とも表から消す。レーンごとにタイマーと読み込みの控えを持ち、
/// 互いの予約で上書きし合わない。
/// </summary>
internal sealed class Standby(FeatureContext f)
{
    // 右を移すのはページ1枚の読み込みで、向かう先が決まり切る前に走ると
    // 使い始めの操作と重なる。2026-12-22 の実機では1日141回走り、54回は
    // 30秒以内に元の行き先へ戻っていた。間に合わない回に通話を押されたら
    // その場で読むので、遅らせても始まらない回は出ない
    public const int FollowDelayMs = 5000;
    // 前面から外れてから通話用へ移すまでの猶予
    public const int BackgroundDelayMs = 15000;
    // 隠れてから右を通話用へ移すまで。隠れた18回のうち10回は3秒以内に戻っていた
    public const int HiddenDelayMs = 3000;
    // そこからさらに置いて、左も通話用へ。左は戻りにも読み直しが要るので長い
    const int LeftParkDelayMs = 7000;
    // 起動で左が描けた後の置き時間。描けた合図の後も、ページは2秒ほど組み立てを続ける
    const int StartupDelayMs = 8000;

    /// <summary>面ごとの待機の状態。予約・読み込み中・読み直しの回数を持つ。</summary>
    sealed class Lane
    {
        public IUiTimer? Timer;
        public string Reason = "";
        // 今読み込んでいる待機の控え。完了の合図で所要時間を1行残す
        public string LoadingId = "", Kind = "";
        public long T0;
        public int Retries;
    }

    readonly Lane _primary = new();
    readonly Lane _mirror = new();
    IUiTimer? _leftTimer;

    Lane LaneOf(CallPage page) => page.Mirror ? _mirror : _primary;

    // 起動のとき、左が描けるのを待つ上限。503 が続いた回でも右は用意する
    const int StartupHoldMs = 20000;
    bool _holding;
    IUiTimer? _holdTimer;

    /// <summary>
    /// 起動の直後は、左が描けるまで右を作らない。前は5秒後に予約して
    /// いたが、窓が前面に来た合図と左の URL の変化が同じ予約を短い方へ
    /// 上書きし、実際には2〜3秒後、左の読み込みの最中に走っていた
    /// （2026-12-22 実機ログ、52回中50回）。通話はここを通らずに
    /// その場で右を作るので、待たせない。
    /// </summary>
    public void HoldUntilLeftSettled()
    {
        _holding = true;
        _holdTimer = f.Ui.CreateTimer(TimeSpan.FromMilliseconds(StartupHoldMs), () => Release("timeout"));
        _holdTimer.Start();
    }

    public void OnLeftSettled()
    {
        Release("left settled");
        // コピーの面は左の切り替えへ追従するのが仕事なので、左が
        // 落ち着くたびにコピーのレーンだけ予約し直す。主の面の予約は
        // 今までどおり、起動・前面化・通話の終わり等の合図に留める
        // （主は通話用で待つのが既定で、左の切り替えで動かす必要がない）
        ScheduleLane(_mirror, FollowDelayMs, "left-settled");
    }

    void Release(string why)
    {
        if (!_holding) return;
        _holding = false;
        _holdTimer?.Stop();
        Log.Write($"standby: startup hold released ({why})");
        Schedule(StartupDelayMs, "startup");
    }

    public void Schedule(int delayMs, string reason)
    {
        ScheduleLane(_primary, delayMs, reason);
        ScheduleLane(_mirror, delayMs, reason);
    }

    void ScheduleLane(Lane lane, int delayMs, string reason)
    {
        // 止めている間の予約は捨ててよい。行き先は走る時の姿で決まる
        if (_holding) return;
        lane.Reason = reason;
        lane.Timer ??= f.Ui.CreateTimer(TimeSpan.FromMilliseconds(delayMs), () =>
        {
            lane.Timer?.Stop();
            _ = RunLaneAsync(lane, lane.Reason);
        });
        lane.Timer.Stop();
        lane.Timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        lane.Timer.Start();
    }

    public void Stop()
    {
        _primary.Timer?.Stop();
        _mirror.Timer?.Stop();
        _leftTimer?.Stop();
    }

    /// <summary>続いている待機の読み込みを通話が引き取る。読み込み中だったかが返る。</summary>
    public bool TakeLoading(CallPage page)
    {
        var lane = LaneOf(page);
        var loading = lane.LoadingId.Length > 0;
        lane.LoadingId = "";
        return loading;
    }

    /// <summary>
    /// 待機先へ面を合わせる。もうそのチャットを持っている回は何も
    /// しない。通話中と、合言葉の続きを録っている間も動かさない。
    /// 後者は、録音のためにこちらが窓を前面へ出すので、今の姿で
    /// 判定すると通話用で待機していた右が左へ追従してしまう。
    /// </summary>
    async Task RunLaneAsync(Lane lane, string reason)
    {
        if (f.CallBusy || f.VoiceCommandBusy || !f.Chat.Ready) return;
        var page = lane == _mirror ? f.MirrorPage : f.PrimaryPage;
        // 長く隠れた回は左も通話用へ。その前に戻った回は左が動かないので、
        // 戻りの読み直しも要らない。出ていれば ParkAsync 側が見送る。
        // 左を動かす分は主のレーンだけが持つ
        if (lane == _primary && f.Window.Hidden)
        {
            _leftTimer ??= f.Ui.CreateTimer(TimeSpan.FromMilliseconds(LeftParkDelayMs), () =>
            { _leftTimer?.Stop(); _ = f.Parking.ParkAsync(); });
            _leftTimer.Stop(); _leftTimer.Start();
        }
        var left = f.Chat.Url;
        var target = lane == _mirror
            ? CallMirror.Decide(left)
            : CallStandby.Decide(left, f.S.CallChatId);
        if (!target.HasTarget) return;
        if (!await page.EnsureAsync()) return;
        if (f.CallBusy || f.VoiceCommandBusy) return;
        var core = page.Core!;
        if (ChatUrl.MatchesChat(core.Source, target.ChatId)
            && lane.LoadingId.Length == 0)
            return;
        if (lane.LoadingId.Equals(target.ChatId, StringComparison.OrdinalIgnoreCase))
            return;   // もう向かっている
        var url = target.Kind != "dedicated" && ChatUrl.MatchesChat(left, target.ChatId)
            ? left : ChatUrl.BuildThreadUrl(f.Defs.ThreadTemplate, target.ChatId);
        lane.LoadingId = target.ChatId;
        lane.Kind = target.Kind;
        lane.T0 = Environment.TickCount64;
        page.BeginNav(url);
        await page.CoverAsync();
        if (f.CallBusy) { lane.LoadingId = ""; return; }
        Log.Write($"standby: {target.Kind} ({reason})");
        try { core.Navigate(url); }
        catch (Exception ex)
        {
            lane.LoadingId = "";
            Log.Write("standby navigate: " + ex.Message);
        }
    }

    /// <summary>
    /// 右の読み込みの完了。待機の分は所要時間を残し、失敗（503等）は
    /// 少し置いて読み直す。待機の読み直しは裏の仕事なので、通話の
    /// 瞬間に失敗を持ち越さないのが目的だ。通話中の失敗は、待っている
    /// 側がその場で読み直すので、ここでは何もしない（合図は CallPage が立てる）。
    /// </summary>
    public void OnCallNavigationCompleted(CallPage page, bool success, string error, int http)
    {
        var lane = LaneOf(page);
        if (lane.LoadingId.Length == 0 || f.CallBusy) return;
        var ms = Environment.TickCount64 - lane.T0;
        if (success)
        {
            Log.Write($"standby loaded: {lane.Kind} ms={ms}");
            lane.LoadingId = "";
            lane.Retries = 0;
            page.EndNav();
            return;
        }
        Log.Write($"standby failed: {lane.Kind} error={error} http={http} ms={ms}");
        lane.LoadingId = "";
        page.EndNav();
        if (++lane.Retries <= 4) ScheduleLane(lane, 5000, "retry");
    }
}
