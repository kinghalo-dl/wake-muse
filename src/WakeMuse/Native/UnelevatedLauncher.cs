using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WakeMuse.Native;

/// <summary>
/// 昇格したプロセスから、未昇格（中整合レベル）のプロセスを起動するためのラッパ。
/// 昇格プロセスから Process.Start で子を起動すると、子は親の昇格トークンを継承して
/// 昇格したままになる（「通常権限で再起動」したつもりでも後継が管理者権限のままに
/// なる）。そこで、常駐しているシェル（explorer.exe）のトークンを複製し、
/// CreateProcessWithTokenW でそのトークンのプロセスとして起動する。
/// 使うのは「通常権限で再起動」と、外部リンクを既定のブラウザで開くとき。
/// </summary>
internal static class UnelevatedLauncher
{
    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint TokenAssignPrimary = 0x0001;
    const uint TokenDuplicate = 0x0002;
    const uint TokenQuery = 0x0008;
    const uint TokenAdjustDefault = 0x0080;
    const uint TokenAdjustSessionId = 0x0100;

    const int SecurityImpersonation = 2;
    const int TokenPrimary = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Cb;
        public string? LpReserved;
        public string? LpDesktop;
        public string? LpTitle;
        public int DwX;
        public int DwY;
        public int DwXSize;
        public int DwYSize;
        public int DwXCountChars;
        public int DwYCountChars;
        public int DwFillAttribute;
        public int DwFlags;
        public short WShowWindow;
        public short CbReserved2;
        public IntPtr LpReserved2;
        public IntPtr StdInputHandle;
        public IntPtr StdOutputHandle;
        public IntPtr StdErrorHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation
    {
        public IntPtr ProcessHandle;
        public IntPtr ThreadHandle;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(
        IntPtr existingToken,
        uint desiredAccess,
        IntPtr tokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessWithTokenW(
        IntPtr token,
        uint logonFlags,
        string? applicationName,
        StringBuilder commandLine,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    static string LastError(string api) => $"{api} に失敗しました（Win32エラー {Marshal.GetLastWin32Error()}）";

    /// <summary>
    /// シェル（explorer.exe）の中整合レベルトークンで exePath を未昇格として起動する。
    /// arguments はそのままコマンドラインへ付ける（例: "--normal-mode"）。
    /// 失敗した場合は false を返し、error に理由を入れる（呼び出し側でフォールバックする）。
    /// </summary>
    public static bool TryLaunch(string exePath, string arguments, out string? error)
    {
        error = null;
        var shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero)
        {
            error = "シェルウィンドウが見つかりません";
            return false;
        }

        GetWindowThreadProcessId(shellWindow, out var shellPid);
        if (shellPid == 0)
        {
            error = "シェルのプロセス ID を取得できません";
            return false;
        }

        var process = OpenProcess(ProcessQueryLimitedInformation, false, shellPid);
        if (process == IntPtr.Zero)
        {
            error = LastError("OpenProcess");
            return false;
        }

        try
        {
            if (!OpenProcessToken(process, TokenDuplicate | TokenQuery, out var token))
            {
                error = LastError("OpenProcessToken");
                return false;
            }

            try
            {
                if (!DuplicateTokenEx(token,
                        TokenAssignPrimary | TokenDuplicate | TokenQuery | TokenAdjustDefault | TokenAdjustSessionId,
                        IntPtr.Zero, SecurityImpersonation, TokenPrimary, out var primaryToken))
                {
                    error = LastError("DuplicateTokenEx");
                    return false;
                }

                try
                {
                    var commandLine = new StringBuilder();
                    commandLine.Append('"').Append(exePath).Append('"');
                    if (!string.IsNullOrWhiteSpace(arguments))
                        commandLine.Append(' ').Append(arguments);
                    var startupInfo = new StartupInfo
                    {
                        Cb = Marshal.SizeOf<StartupInfo>(),
                        LpDesktop = @"winsta0\default",
                    };
                    if (!CreateProcessWithTokenW(primaryToken, 0, null, commandLine, 0, IntPtr.Zero,
                            Path.GetDirectoryName(exePath), ref startupInfo, out var processInfo))
                    {
                        error = LastError("CreateProcessWithTokenW");
                        return false;
                    }

                    CloseHandle(processInfo.ThreadHandle);
                    CloseHandle(processInfo.ProcessHandle);
                    return true;
                }
                finally
                {
                    CloseHandle(primaryToken);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }
}
