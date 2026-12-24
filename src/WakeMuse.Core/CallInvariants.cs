namespace WakeMuse.Core;

/// <summary>
/// 通話の不変条件。開始の成否や窓の外形は、ここで判定だけを持つ。
/// セッションと中継は PC 操作の門であり、通話開始の条件に入れない。
/// </summary>
public static class CallInvariants
{
    public static readonly string[] CallSources =
        ["tray-call", "wake-word", "wake-command", "tap", "bar"];

    public static bool IsCallSource(string? source) =>
        CallSources.Contains(source ?? "", StringComparer.Ordinal);

    /// <summary>通話の入口は、どれも CallSession の開始へ合流する。</summary>
    public static bool SameStartPath(string? source) => IsCallSource(source);

    /// <summary>左パークのどの状態でも、通話開始は止めない。</summary>
    public static bool ParkBlocksStart(string? park) => false;

    /// <summary>セッションオフや中継停止は、通話開始を止めない。</summary>
    public static bool SessionBlocksStart(bool sessionOpen, bool relayUp)
    {
        _ = sessionOpen;
        _ = relayUp;
        return false;
    }

    public static bool OuterSizeUnchanged(double width0, double height0, double width1, double height1) =>
        Math.Abs(width0 - width1) < 0.5 && Math.Abs(height0 - height1) < 0.5;

    /// <summary>
    /// 開始・終了の直前と直後だけを比べる。前回の通話時点との差は、
    /// あいだの手動リサイズなので、開始・終了の違反にしない。
    /// </summary>
    public static bool CallTransitionKeepsOuter(
        double beforeW, double beforeH, double afterW, double afterH) =>
        OuterSizeUnchanged(beforeW, beforeH, afterW, afterH);

    /// <summary>
    /// 通話と通話のあいだに外形が変わったか。開始処理の違反ではない。
    /// </summary>
    public static bool SizeChangedBetweenCalls(
        double lastCallW, double lastCallH, double nowW, double nowH) =>
        lastCallW > 0 && !OuterSizeUnchanged(lastCallW, lastCallH, nowW, nowH);

    /// <summary>割り振りの合計は窓幅に収まり、窓の外形そのものは変えない。</summary>
    public static bool SplitKeepsOuterWidth(double windowWidth, CallLayout.Plan plan)
    {
        if (windowWidth <= 0) return false;
        var used = plan.ChatVisible ? plan.MuseWidth + plan.ChatWidth : plan.MuseWidth;
        return Math.Abs(used - windowWidth) < 0.6;
    }

    /// <summary>通話の終了で、左パークをどう始末するか。</summary>
    public enum ParkAfterCall { Leave, Return, ClearOnly }

    /// <summary>
    /// 通話のために通話用へ移っていた左は、通話が終わったら元のページへ
    /// 戻す（終了で左の表示も元の状態へ戻る、が合格条件）。窓が隠れている
    /// 回は今は戻さない。次のチャット閲覧の呼び出し（トレイ/ホットキー/
    /// タスクバー）が戻す。移し損ねた回（Failed）は左が既に元のページに
    /// いるので、状態だけ畳む。
    /// </summary>
    public static ParkAfterCall ParkAfterCallDecision(string? park, bool windowHidden)
    {
        if (windowHidden) return ParkAfterCall.Leave;
        return park switch
        {
            "Parked" or "Parking" => ParkAfterCall.Return,
            "Failed" => ParkAfterCall.ClearOnly,
            _ => ParkAfterCall.Leave,
        };
    }
}

/// <summary>通話の状態。入口では分岐しない。</summary>
public enum CallPhase { Standby, Starting, InCall, Ending }

public static class CallPhaseMachine
{
    public static CallPhase Start(CallPhase phase) =>
        phase == CallPhase.Standby ? CallPhase.Starting : phase;

    public static CallPhase Connected(CallPhase phase) =>
        phase == CallPhase.Starting ? CallPhase.InCall : phase;

    public static CallPhase End(CallPhase phase) =>
        phase is CallPhase.Starting or CallPhase.InCall ? CallPhase.Ending : phase;

    public static CallPhase Settled(CallPhase phase) =>
        phase == CallPhase.Ending ? CallPhase.Standby : phase;
}
