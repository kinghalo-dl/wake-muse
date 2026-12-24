namespace WakeMuse.Core;

/// <summary>
/// 通話開始1回分の計測を1行へ整える。待ち方や押し方はここでは変えない。
/// </summary>
public static class CallStartLog
{
    public static string Format(
        string source, string target, string standby, int reload, string reloadWhy,
        long showMs, long ensureMs, long waitChatMs, long readyMs, long armedMs,
        long phoneMs, long phoneWaitMs, int phoneScans,
        long cardMs, long avatarMs, long revealMs, long coverMs,
        string revealReason, double scriptAvgMs, double scriptMaxMs, int scriptBytes,
        string tray = "", bool still = false, long stillMs = 0)
    {
        var line = "call timing"
            + $" source={source} target={target} standby={standby} reload={reload}"
            + (reloadWhy.Length > 0 ? $" reloadWhy={reloadWhy}" : "")
            + $" showMs={showMs} ensureMs={ensureMs} waitChatMs={waitChatMs}"
            + $" readyMs={readyMs} armedMs={armedMs} phoneMs={phoneMs}"
            + $" phoneWaitMs={phoneWaitMs} phoneScans={phoneScans}"
            + $" cardMs={cardMs} avatarMs={avatarMs} revealMs={revealMs} coverMs={coverMs}"
            + $" revealReason={revealReason}"
            + $" scriptAvgMs={scriptAvgMs:0.0} scriptMaxMs={scriptMaxMs:0.0} scriptBytes={scriptBytes}"
            + (still ? $" still=1 stillMs={stillMs}" : " still=0");
        return tray.Length > 0 ? line + " " + tray : line;
    }

    public static string Tray(bool rightOnDedicated, double rightWidth, string leftPark) =>
        $"tray rightDedicated={(rightOnDedicated ? 1 : 0)} rightW={rightWidth:0} leftPark={leftPark}";
}
