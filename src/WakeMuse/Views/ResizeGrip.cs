using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WakeMuse.Views;

/// <summary>
/// WebView2 の高さの左右の端で窓幅を変えるための、透明な掴み代。
///
/// WindowChrome の ResizeBorderThickness は WPF が描いている面にしか
/// 効かない。WebView2 は別の HWND で、しかも中身の Chromium は別
/// プロセスなので、端のマウスは向こうが全部取って、こちらの窓には
/// WM_NCHITTEST すら来ない（サブクラス化もプロセスが違って効かない）。
/// 余白を戻せば掴めるようにはなるが、窓はタイトルと WebView と
/// 下部バーだけ、という姿が崩れる（2026-12-22 作者）。
///
/// そこで端に細いネイティブ窓を重ねる。WPF の要素では HWND の下に
/// 隠れてしまうので、ここだけは本物の子窓だ。掴まれたら窓本体へ
/// WM_NCLBUTTONDOWN を渡すだけなので、引っ張っている間の動きも
/// 最小幅もスナップも、Windows 標準のままになる。
///
/// 幅は WindowChrome の掴み代と同じ 6 DIP。タイトルやバーで掴む回と
/// 感触が変わらない。何も描かないので、見た目には何も足さない。
/// </summary>
internal sealed class ResizeGrip : HwndHost
{
    public const double GripWidth = 6;

    readonly Window _window;
    readonly bool _left;

    public ResizeGrip(Window window, bool left)
    {
        _window = window;
        _left = left;
        Width = GripWidth;
        HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        // WS_EX_LAYERED は実機で err=87 で作れなかった（WindowChrome の
        // 窓の下では重ね合わせの子窓を持てない）。代わりに
        // WS_EX_TRANSPARENT で下の WebView2 を先に描かせ、自分は
        // 何も描かない。αで薄めるより素直で、明るいテーマでも色が残らない
        var hwnd = CreateWindowEx(
            WS_EX_TRANSPARENT, "STATIC", "",
            WS_CHILD | WS_VISIBLE | SS_NOTIFY,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        Services.Log.Write($"resize grip {(_left ? "left" : "right")} hwnd={hwnd != IntPtr.Zero} err={Marshal.GetLastWin32Error()}");
        return new HandleRef(this, hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

    /// <summary>
    /// WebView2 より上に居続ける。通話用の右の面は後から作られるので、
    /// 放っておくと向こうが上に来て、通話中だけ右端が掴めなくなる。
    /// </summary>
    public void BringToFront()
    {
        if (Handle != IntPtr.Zero)
            SetWindowPos(Handle, HWND_TOP, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam,
        ref bool handled)
    {
        if (msg == WM_PAINT) { ValidateRect(hwnd, IntPtr.Zero); handled = true; return IntPtr.Zero; }
        if (msg == WM_ERASEBKGND) { handled = true; return (IntPtr)1; }
        // 最大化している間は掴み代にしない。Windows 標準でも端は死ぬ
        if (_window.WindowState == WindowState.Maximized)
            return base.WndProc(hwnd, msg, wParam, lParam, ref handled);

        if (msg == WM_SETCURSOR)
        {
            SetCursor(LoadCursor(IntPtr.Zero, IDC_SIZEWE));
            handled = true;
            return (IntPtr)1;
        }
        if (msg == WM_LBUTTONDOWN)
        {
            var top = new WindowInteropHelper(_window).Handle;
            if (top != IntPtr.Zero)
            {
                // 掴んだ場所は画面座標で渡す。子窓の座標のまま渡すと
                // Windows が引っ張りの起点を取り違える
                var p = new PointNative
                {
                    X = (short)((long)lParam & 0xFFFF),
                    Y = (short)(((long)lParam >> 16) & 0xFFFF),
                };
                ClientToScreen(hwnd, ref p);
                SetForegroundWindow(top);
                ReleaseCapture();
                SendMessage(top, WM_NCLBUTTONDOWN,
                    (IntPtr)(_left ? HTLEFT : HTRIGHT),
                    (IntPtr)((p.Y << 16) | (p.X & 0xFFFF)));
            }
            handled = true;
            return IntPtr.Zero;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, SS_NOTIFY = 0x00000100;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014, WM_SETCURSOR = 0x0020, WM_LBUTTONDOWN = 0x0201, WM_NCLBUTTONDOWN = 0x00A1;
    const int HTLEFT = 10, HTRIGHT = 11;
    const int SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr HWND_TOP = IntPtr.Zero;
    static readonly IntPtr IDC_SIZEWE = (IntPtr)32644;

    [StructLayout(LayoutKind.Sequential)]
    struct PointNative { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? n);
    [DllImport("user32.dll")] static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, int flags);
    [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr inst, IntPtr name);
    [DllImport("user32.dll")] static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref PointNative p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
}
