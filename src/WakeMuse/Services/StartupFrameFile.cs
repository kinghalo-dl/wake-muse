using System.IO;
using System.Security.Cryptography;
using WakeMuse.Core;

namespace WakeMuse.Services;

/// <summary>
/// 起動で最初に出す絵の置き場所。1枚だけを上書きで持つ。チャットの
/// 中身が写るので、接続パスワードと同じくこのユーザーだけが開ける形で
/// 包む。読めない回と書けない回は、絵が無いだけで起動は変わらない。
/// </summary>
public static class StartupFrameFile
{
    static readonly object Gate = new();
    static byte[]? _last;

    public static RestoreFrame? Load()
    {
        try
        {
            lock (Gate)
            {
                if (!File.Exists(AppPaths.StartupFrame)) return null;
                return RestoreFrame.Unpack(ProtectedData.Unprotect(
                    File.ReadAllBytes(AppPaths.StartupFrame), null, DataProtectionScope.CurrentUser),
                    Environment.TickCount64);
            }
        }
        catch (Exception ex) { Log.Write("startup frame load: " + ex.Message); return null; }
    }

    public static void Save(RestoreFrame frame)
    {
        if (!frame.ForStartup) return;
        try
        {
            lock (Gate)
            {
                // 30秒ごとに来るので、変わっていない絵は書かない
                if (_last is not null && _last.AsSpan().SequenceEqual(frame.Png)) return;
                var temp = AppPaths.StartupFrame + ".tmp";
                File.WriteAllBytes(temp, ProtectedData.Protect(frame.Pack(), null, DataProtectionScope.CurrentUser));
                File.Move(temp, AppPaths.StartupFrame, overwrite: true);
                _last = frame.Png;
            }
        }
        catch (Exception ex) { Log.Write("startup frame save: " + ex.Message); }
    }

    public static void Delete()
    {
        try { lock (Gate) { _last = null; File.Delete(AppPaths.StartupFrame); } }
        catch (Exception ex) { Log.Write("startup frame delete: " + ex.Message); }
    }
}
