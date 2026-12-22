using System.Diagnostics;
using System.IO;
using WakeMuse.Native;

namespace WakeMuse.Services;

/// <summary>外部リンクを Windows の既定のブラウザで開く。</summary>
internal static class BrowserLauncher
{
    /// <returns>渡せたか。false なら呼び側がアプリの中で開く。</returns>
    public static bool TryOpen(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)
            || u.Scheme is not ("http" or "https")) return false;
        try
        {
            if (BridgeService.Elevated)
            {
                // そのまま起動するとブラウザまで管理者権限になる
                var rundll = Path.Combine(Environment.SystemDirectory, "rundll32.exe");
                if (!UnelevatedLauncher.TryLaunch(rundll,
                        "url.dll,FileProtocolHandler " + u.AbsoluteUri, out var error))
                    throw new InvalidOperationException(error);
            }
            else
            {
                using var _ = Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
            }
            Log.Write("external link opened in browser host=" + u.Host);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("external link open failed host=" + u.Host + " " + ex.Message);
            return false;
        }
    }
}