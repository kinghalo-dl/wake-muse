namespace WakeMuse.Core;

/// <summary>
/// ラベル一致の通話ボタンが無効なあいだの待ち。探索はページ側で、
/// ここは間隔・上限とログの行だけを持つ。
/// </summary>
public static class PhoneWait
{
    public const int IntervalMs = 250;
    public const int TimeoutMs = 8000;

    public static string Scan(int scan, string diag) =>
        $"phone wait scan={scan} {diag}";

    public static string Enabled(int scan) =>
        $"phone wait enabled scan={scan}";

    public static string Timeout(int scans) =>
        $"phone wait timeout scans={scans} intervalMs={IntervalMs} limitMs={TimeoutMs}";
}
