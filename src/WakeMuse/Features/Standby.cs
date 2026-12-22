using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 右の通話専用が待機するチャットを合わせ続ける分（2026-12-22 作者案）。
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
    IUiTimer? _leftTimer;
    IUiTimer? _timer;
    string _reason = "";
    // 今読み込んでいる待機の控え。完了の合図で所要時間を1行残す
    string _loadingId = "", _kind = "";
    long _t0;
    int _retries;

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

    public void OnLeftSettled() => Release("left settled");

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
        // 止めている間の予約は捨ててよい。行き先は走る時の姿で決まる
        if (_holding) return;
        _reason = reason;
        _timer ??= f.Ui.CreateTimer(TimeSpan.FromMilliseconds(delayMs), () =>
        {
            _timer?.Stop();
            _ = RunAsync(_reason);
        });
        _timer.Stop();
        _timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _timer.Start();
    }

    public void Stop() => _timer?.Stop();

    /// <summary>続いている待機の読み込みを通話が引き取る。読み込み中だったかが返る。</summary>
    public bool TakeLoading()
    {
        var loading = _loadingId.Length > 0;
        _loadingId = "";
        return loading;
    }

    /// <summary>
    /// 待機先へ右を合わせる。もうそのチャットを持っている回は何も
    /// しない。通話中と、合言葉の続きを録っている間も動かさない。
    /// 後者は、録音のためにこちらが窓を前面へ出すので、今の姿で
    /// 判定すると通話用で待機していた右が左へ追従してしまう。
    /// </summary>
    async Task RunAsync(string reason)
    {
        if (f.CallBusy || f.VoiceCommandBusy || !f.Chat.Ready) return;
        // 長く隠れた回は左も通話用へ。その前に戻った回は左が動かないので、
        // 戻りの読み直しも要らない。出ていれば ParkAsync 側が見送る
        if (f.Window.Hidden)
        {
            _leftTimer ??= f.Ui.CreateTimer(TimeSpan.FromMilliseconds(LeftParkDelayMs), () =>
            { _leftTimer?.Stop(); _ = f.Parking.ParkAsync(); });
            _leftTimer.Stop(); _leftTimer.Start();
        }
        var left = f.Chat.Url;
        var target = CallStandby.Decide(f.Window.InFront, left, f.S.CallChatId);
        if (!target.HasTarget) return;
        if (!await f.CallPage.EnsureAsync()) return;
        if (f.CallBusy || f.VoiceCommandBusy) return;
        var core = f.CallPage.Core!;
        if (ChatUrl.MatchesChat(core.Source, target.ChatId)
            && _loadingId.Length == 0)
            return;
        if (_loadingId.Equals(target.ChatId, StringComparison.OrdinalIgnoreCase))
            return;   // もう向かっている
        var url = target.Kind == "follow" && ChatUrl.MatchesChat(left, target.ChatId)
            ? left : ChatUrl.BuildThreadUrl(f.Defs.ThreadTemplate, target.ChatId);
        _loadingId = target.ChatId;
        _kind = target.Kind;
        _t0 = Environment.TickCount64;
        f.CallPage.BeginNav(url);
        await f.CallPage.CoverAsync();
        if (f.CallBusy) { _loadingId = ""; return; }
        Log.Write($"standby: {target.Kind} ({reason})");
        try { core.Navigate(url); }
        catch (Exception ex)
        {
            _loadingId = "";
            Log.Write("standby navigate: " + ex.Message);
        }
    }

    /// <summary>
    /// 右の読み込みの完了。待機の分は所要時間を残し、失敗（503等）は
    /// 少し置いて読み直す。待機の読み直しは裏の仕事なので、通話の
    /// 瞬間に失敗を持ち越さないのが目的だ。通話中の失敗は、待っている
    /// 側がその場で読み直すので、ここでは何もしない（合図は CallPage が立てる）。
    /// </summary>
    public void OnCallNavigationCompleted(bool success, string error, int http)
    {
        if (_loadingId.Length == 0 || f.CallBusy) return;
        var ms = Environment.TickCount64 - _t0;
        if (success)
        {
            Log.Write($"standby loaded: {_kind} ms={ms}");
            _loadingId = "";
            _retries = 0;
            f.CallPage.EndNav();
            return;
        }
        Log.Write($"standby failed: {_kind} error={error} http={http} ms={ms}");
        _loadingId = "";
        f.CallPage.EndNav();
        if (++_retries <= 4) Schedule(5000, "retry");
    }
}
