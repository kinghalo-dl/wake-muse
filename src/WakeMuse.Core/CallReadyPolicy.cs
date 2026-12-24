namespace WakeMuse.Core;

/// <summary>
/// 通話開始で右ページが描けるまでの待ち。窓の寸法は変えない。
/// 描画の猶予を過ぎても描けない回だけ、1回読み直す。
/// </summary>
public static class CallReadyPolicy
{
    public const int DrawGraceMs = 1500;
    public const int MaxStartReloads = 1;

    public static bool ShouldReload(long waitedMs, int reloads, bool navFailed)
    {
        if (reloads >= MaxStartReloads) return false;
        if (navFailed) return true;
        return waitedMs >= DrawGraceMs;
    }
}
