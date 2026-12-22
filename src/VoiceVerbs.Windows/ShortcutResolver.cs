using System.Runtime.InteropServices;
using System.Text;

namespace WakeMuse.VoiceVerbs.Windows;

/// <summary>
/// ブラウザを開くときだけ、ショートカット（.lnk）を実体へ解決します。
///
/// 台帳の材料はスタートメニューのショートカットなので、そのままでは
/// ブラウザの起動先も .lnk になります。シェル経由で .lnk を開くと
/// `--new-window` のような引数を渡せないため、URL は既存ブラウザの
/// タブとして開いてしまいます。利用者が導入で最初に転ぶのはここです。
///
/// app.open の方は解決しません。ショートカットのオプションと作業
/// フォルダは登録が正本で、実体に置き換えると本人が付けた意味が
/// 変わるからです。ここで解決するのは、引数を渡す必要がある
/// ブラウザ起動（url.open と温め）だけです。
///
/// ショートカットに書かれた引数（プロファイル指定など）と作業フォルダは
/// 捨てずに一緒に返します。解決できなければ null を返し、呼び側は
/// 既定ブラウザへ落として degraded に残します。
/// </summary>
public static class ShortcutResolver
{
    public sealed record Launch(string Exe, IReadOnlyList<string> Args, string? WorkingDirectory);

    public static bool IsShortcut(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ブラウザの起動先を、引数を渡せる形にします。実体ならそのまま、
    /// .lnk なら実体＋ショートカットの引数です。使えなければ null。
    /// </summary>
    public static Launch? BrowserLaunch(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        if (!IsShortcut(path)) return new Launch(path, Array.Empty<string>(), null);

        try
        {
            var type = Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046"));
            if (type is null || Activator.CreateInstance(type) is not IShellLinkW link)
                return null;
            try
            {
                ((IPersistFile)link).Load(path, 0);
                var target = new StringBuilder(1024);
                // SLGP_RAWPATH ではなく通常の経路。環境変数は展開済みで返る
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                var exe = target.ToString();
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return null;

                var args = new StringBuilder(1024);
                link.GetArguments(args, args.Capacity);
                var work = new StringBuilder(1024);
                link.GetWorkingDirectory(work, work.Capacity);
                var dir = work.ToString();
                return new Launch(exe, SplitCommandLine(args.ToString()),
                    Directory.Exists(dir) ? dir : null);
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
        catch
        {
            // 壊れた .lnk や COM が使えない環境。既定ブラウザへ落とす
            return null;
        }
    }

    /// <summary>
    /// ショートカットの引数を Windows の規則で割ります。空白で素朴に
    /// 割ると、引用符で囲まれたプロファイルのパスが壊れます。
    /// </summary>
    public static IReadOnlyList<string> SplitCommandLine(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return Array.Empty<string>();
        // CommandLineToArgvW は先頭をプログラム名として扱うので、仮の名前を置く
        var argv = CommandLineToArgvW("wake-muse " + args, out var count);
        if (argv == IntPtr.Zero) return Array.Empty<string>();
        try
        {
            var list = new List<string>();
            for (var i = 1; i < count; i++)
            {
                var ptr = Marshal.ReadIntPtr(argv, i * IntPtr.Size);
                if (Marshal.PtrToStringUni(ptr) is { } value) list.Add(value);
            }
            return list;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile,
            int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName,
            int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir,
            int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs,
            int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath,
            int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr hMem);
}
