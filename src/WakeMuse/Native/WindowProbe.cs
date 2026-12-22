using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WakeMuse.Native;

public sealed record WindowInfo(IntPtr Handle, string Title, string Class, int ProcessId, string Executable);

/// <summary>
/// user32 のウィンドウ照会。入力は送らない。
///
/// 列挙は既定で軽い方（題名・クラス・PID だけ）にしてある。題名しか
/// 見ない待ち（waitTitle、200msごと最大120秒）と UIA の根探しが、全窓の
/// 実行ファイルまで開く形になっていたためだ。実行ファイルが要る回は
/// needExecutable か WithExecutable で明示する。その取得も
/// Process.MainModule（モジュール列挙）ではなく、制限つき照会の
/// ハンドル1つで実行ファイルのパスだけを聞く1往復にしてある。
/// PID ごとの覚え書きの寿命は、列挙1回か呼び側が渡した辞書の中に閉じる。
/// 命令をまたぐキャッシュは作らない。PID は再利用されるので、範囲判定で
/// 古い実行ファイルを信じる事故になる。
/// </summary>
public static class WindowProbe
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    // GetWindowText は相手の窓へ WM_GETTEXT を送るので、固まったアプリの
    // 窓が1つあるだけで列挙全体が引きずられる。InternalGetWindowText は
    // ウィンドウマネージャが控えている題名をそのまま読む
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int InternalGetWindowText(IntPtr h, StringBuilder t, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder t, int n);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int n);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    const uint GA_ROOT = 2;
    const uint ProcessQueryLimitedInformation = 0x1000;
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);

    public static IntPtr ForegroundHandle() => GetForegroundWindow();
    public static bool Exists(IntPtr h) => h != IntPtr.Zero && IsWindow(h);
    public static IntPtr RootOf(IntPtr h) => h == IntPtr.Zero ? IntPtr.Zero : GetAncestor(h, GA_ROOT);
    public static IntPtr RootAtPoint(int x, int y) => RootOf(WindowFromPoint(new Point { X = x, Y = y }));

    public static string TitleOf(IntPtr h)
    { if (h == IntPtr.Zero) return ""; var sb = new StringBuilder(512); InternalGetWindowText(h, sb, sb.Capacity); return sb.ToString(); }
    public static string ClassOf(IntPtr h)
    { if (h == IntPtr.Zero) return ""; var sb = new StringBuilder(256); GetClassName(h, sb, sb.Capacity); return sb.ToString(); }
    public static int ProcessIdOf(IntPtr h)
    { if (h == IntPtr.Zero) return 0; GetWindowThreadProcessId(h, out var pid); return (int)pid; }

    /// <summary>
    /// 実行ファイルのフルパス。取れなければ空。制限つき照会は管理者権限の
    /// アプリにも通るので、MainModule が例外で落ちていた相手もここでは読める。
    /// </summary>
    public static string ExecutableOf(int pid)
    {
        if (pid <= 0) return "";
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            var name = new StringBuilder(1024);
            var size = name.Capacity;
            if (QueryFullProcessImageNameW(process, 0, name, ref size)) return name.ToString();
            // 足りなかった回は size に必要な大きさが入る。1回だけ広げて試す
            if (size <= name.Capacity) return "";
            name = new StringBuilder(size);
            size = name.Capacity;
            return QueryFullProcessImageNameW(process, 0, name, ref size) ? name.ToString() : "";
        }
        finally { CloseHandle(process); }
    }

    /// <summary>プロセス名は実行ファイルのパスから切り出す。同じPIDを開き直して聞かない。</summary>
    public static string? ProcessNameOf(WindowInfo w) =>
        w.Executable.Length == 0 ? null : Path.GetFileNameWithoutExtension(w.Executable);

    /// <summary>
    /// 軽い列挙で得た窓に実行ファイルを足す。覚え書きは呼び側の辞書で、
    /// その列挙の間だけ生きる前提（失敗したPIDの空も覚える）。絞り込みを
    /// 先に済ませて、残った窓の分だけ開く使い方を想定している。
    /// </summary>
    public static WindowInfo WithExecutable(WindowInfo w, Dictionary<int, string> seen)
    {
        if (!seen.TryGetValue(w.ProcessId, out var executable))
            seen[w.ProcessId] = executable = ExecutableOf(w.ProcessId);
        return w with { Executable = executable };
    }

    public static (int X, int Y, int W, int H)? RectOf(IntPtr h) =>
        GetWindowRect(h, out var r) ? (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : null;

    /// <summary>窓1つの素性。1つだけなので実行ファイルまで取る。</summary>
    public static WindowInfo? Describe(IntPtr h)
    {
        if (!Exists(h)) return null;
        var pid = ProcessIdOf(h);
        return new WindowInfo(h, TitleOf(h), ClassOf(h), pid, ExecutableOf(pid));
    }

    /// <summary>
    /// 画面に実際に描かれているか。IsWindowVisible だけだと、最小化した
    /// 窓や別デスクトップの窓（DWM の cloaked）まで見えることになる。
    /// 撮影に写り込む相手を数えるときは、こちらで絞る。
    /// </summary>
    public static bool IsOnScreen(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindowVisible(h) || IsIconic(h)) return false;
        try { return DwmGetWindowAttribute(h, 14, out var cloaked, 4) != 0 || cloaked == 0; }
        catch { return true; }
    }

    /// <summary>
    /// 見えているトップレベルの窓。既定は題名・クラス・PID だけで、
    /// Executable は空になる。needExecutable の回は、この列挙の間だけ
    /// PID ごとに覚えて、同じアプリの窓がいくつあっても1回しか開かない。
    /// </summary>
    public static List<WindowInfo> TopLevelWindows(bool needExecutable = false)
    {
        var list = new List<WindowInfo>();
        var seen = needExecutable ? new Dictionary<int, string>() : null;
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && Exists(h))
            {
                var w = new WindowInfo(h, TitleOf(h), ClassOf(h), ProcessIdOf(h), "");
                list.Add(seen is null ? w : WithExecutable(w, seen));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
