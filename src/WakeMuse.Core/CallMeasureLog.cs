namespace WakeMuse.Core;

/// <summary>
/// 通話まわりの計測ログの1行。判定や再生そのものはここでは行わない。
/// </summary>
public static class CallMeasureLog
{
    public static string OuterTransition(string when, string source,
        double beforeW, double beforeH, double afterW, double afterH) =>
        CallInvariants.CallTransitionKeepsOuter(beforeW, beforeH, afterW, afterH)
            ? $"call window size {when} {afterW:0}x{afterH:0} source={source}"
            : $"call window size changed {when} {beforeW:0}x{beforeH:0} -> {afterW:0}x{afterH:0} source={source}";

    public static string BetweenCalls(double lastW, double lastH, double nowW, double nowH) =>
        $"call window size between-calls {lastW:0}x{lastH:0} -> {nowW:0}x{nowH:0} source=between-calls";

    public static string WindowSize(string source, double beforeW, double beforeH,
        double afterW, double afterH, bool callEngaged) =>
        $"window size {source} {beforeW:0}x{beforeH:0} -> {afterW:0}x{afterH:0} call={(callEngaged ? 1 : 0)}";

    public static string EndSearch(int poll, long coverMs, string? summary) =>
        $"call end search poll={poll} coverMs={coverMs} {(string.IsNullOrWhiteSpace(summary) ? "empty" : summary.Trim())}";

    public static string Chime(string name, string source, int volumePercent) =>
        $"chime play name={name} source={source} vol={volumePercent}";
}
