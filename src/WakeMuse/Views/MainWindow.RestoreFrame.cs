using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using WakeMuse.Core;
using WakeMuse.Features;
using WakeMuse.Services;

namespace WakeMuse.Views;

/// <summary>
/// 復帰の静止画（2026-12-22 作者採用「それ採用しよ。早くて滑らかな方がいい」）。
/// 隠れる前のページの絵をメモリにだけ持っておき、戻した瞬間に出す。
/// 裏で本物のページが描けるのを待って、描けた合図で1フレームで差し替える。
///
/// 絵は別窓のクリック透過オーバーレイで出す。WebView2 は HWND なので
/// WPF の要素を上に重ねられないためだ。透過なのでクリックもスクロールも
/// 本物のページへそのまま届く。加えて低レベルのフックで、本人が触った
/// 瞬間に絵を消す（絵の上で操作が吸われる形にしない）。
/// 大きさが変わっていた回は出さない。引き伸ばした絵は位置がずれる。
/// </summary>
public sealed partial class MainWindow
{
    readonly RestoreFrameStore _frames = new();
    bool _frameCaptureBusy;
    DispatcherTimer? _frameDebounce, _framePeriodic;
    FrameOverlayWindow? _frameOverlay;
    int _frameToken;
    long _frameShownAt;
    string _frameSource = "";

    // ── 取り込み ──────────────────────────────────────────────────────

    void IWindowPort.ScheduleFrameCapture(string reason, int delayMs) =>
        ScheduleRestoreFrameCapture(reason, delayMs);
    Task IWindowPort.CaptureFrameAsync(string reason, bool allowHidden) =>
        CaptureRestoreFrameAsync(reason, allowHidden);
    void IWindowPort.ShowFrame(string url, string source) => TryShowRestoreFrame(url, source);
    void ScheduleRestoreFrameCapture(string reason, int delayMs = 2200)
    {
        EnsureFramePeriodic();
        _frameDebounce?.Stop();
        _frameDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        _frameDebounce.Tick += async (_, _) =>
        {
            _frameDebounce?.Stop();
            await CaptureRestoreFrameAsync(reason);
        };
        _frameDebounce.Start();
    }

    void EnsureFramePeriodic()
    {
        if (_framePeriodic is not null) return;
        _framePeriodic = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _framePeriodic.Tick += async (_, _) =>
        {
            // 見えている間の更新は前面で落ち着いている回だけ。常時の
            // 取り込みで CPU を食う形にはしない（間隔30秒、1回は
            // 実測でログに出る）
            if (!IsVisible || HiddenNow || _app.State.ChatCovered || _app.State.CallBusy || _callLayoutEngaged) return;
            await CaptureRestoreFrameAsync("periodic");
        };
        _framePeriodic.Start();
    }

    /// <summary>
    /// 今のページの絵。隠れた窓では、窓が出るまで終わらない回がある
    /// （2026-12-22 実機で最長23分）。待ち切らずに諦める。
    /// </summary>
    async Task<byte[]?> CapturePngAsync()
    {
        var stream = new MemoryStream();
        var shot = _web.CoreWebView2.CapturePreviewAsync(
            CoreWebView2CapturePreviewImageFormat.Png, stream);
        if (await Task.WhenAny(shot, Task.Delay(500)) != shot)
        {
            _ = shot.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }
        await shot;
        return stream.ToArray();
    }

    async Task CaptureRestoreFrameAsync(string reason, bool allowHidden = false)
    {
        if (_frameCaptureBusy || !_webReady) return;
        if (!allowHidden && HiddenNow) return;
        if (_app.State.ChatCovered || _web.ActualWidth < 50 || _web.ActualHeight < 50) return;
        _frameCaptureBusy = true;
        var t0 = Environment.TickCount64;
        try
        {
            var url = _web.CoreWebView2.Source ?? "";
            if (!ChatUrl.IsMuseUrl(url)) return;
            if (await CapturePngAsync() is not { } png)
            { Log.Write($"restore frame capture gave up reason={reason} hidden={HiddenNow}"); return; }
            // 真っ白やベタだけの回は絵として使えない。ページ色の覆いの
            // 方が正直なので、極端に小さい分は捨てる
            if (png.Length < 6000) { Log.Write($"restore frame skip small reason={reason} bytes={png.Length}"); return; }
            if ((_web.CoreWebView2.Source ?? "") != url) return;   // 取り込み中に遷移した
            var frame = new RestoreFrame(png, url, _web.ActualWidth, _web.ActualHeight,
                Environment.TickCount64);
            _frames.Put(frame);
            _app.SaveStartupFrame(frame);
            Log.Write($"restore frame capture reason={reason} page={_app.PageLabel(url)} "
                    + $"bytes={png.Length} ms={Environment.TickCount64 - t0}");
        }
        catch (Exception ex) { Log.Write("restore frame capture failed: " + ex.Message); }
        finally { _frameCaptureBusy = false; }
    }

    // ── 表示と差し替え ────────────────────────────────────────────────

    bool TryShowRestoreFrame(string targetUrl, string source)
    {
        if (_frameOverlay is not null || (!_webReady && source != StartupSource)) return false;
        var frame = _frames.Find(targetUrl);
        if (frame is null) { Log.Write($"restore frame show ({source}): none page={_app.PageLabel(targetUrl)}"); return false; }
        if (!RestoreFrame.SizeMatches(_web.ActualWidth, _web.ActualHeight, frame.Width, frame.Height))
        {
            Log.Write($"restore frame show ({source}): size mismatch "
                    + $"frame={frame.Width:0}x{frame.Height:0} now={_web.ActualWidth:0}x{_web.ActualHeight:0}");
            return false;
        }
        try
        {
            var img = new BitmapImage();
            using (var ms = new MemoryStream(frame.Png))
            {
                img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad;
                img.StreamSource = ms; img.EndInit();
            }
            img.Freeze();
            var origin = _web.PointToScreen(new Point(0, 0));
            var overlay = new FrameOverlayWindow(img)
            {
                Left = origin.X, Top = origin.Y,
                Width = frame.Width, Height = frame.Height,
            };
            // 起動は前面を取れない回がある。本体の窓のすぐ上に付けておけば、
            // 前面かどうかによらず出せて、ほかのアプリには被らない
            if (source == StartupSource) { overlay.Topmost = false; overlay.Owner = this; }
            _frameOverlay = overlay;
            _frameShownAt = Environment.TickCount64;
            _frameSource = source;
            var token = ++_frameToken;
            overlay.Show();
            InstallFrameHooks();
            Log.Write($"restore frame show ({source}): page={_app.PageLabel(frame.Url)} "
                    + $"ageMs={Environment.TickCount64 - frame.AtTick}");
            _ = source == StartupSource ? WatchStartupFrameAsync(token, frame)
                : WatchRestoreFrameAsync(token, targetUrl);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("restore frame show failed: " + ex.Message);
            _frameOverlay = null;
            return false;
        }
    }

    // ── 起動の絵 ──
    const string StartupSource = "startup";

    /// <summary>
    /// 前回のメインチャットの絵を、ページの用意より先に出す。窓の大きさが
    /// 前回と違う回と、初回の案内の間は出さない。
    /// </summary>
    async Task ShowStartupFrameAsync(Task<RestoreFrame?> loading)
    {
        if (!S.FirstRunDone || await loading is not { } frame) return;
        if (HiddenNow || _railFixedLogged || _app.State.CallBusy) return;   // もう要らない
        _frames.Put(frame);
        if (TryShowRestoreFrame(frame.Url, StartupSource))
            Log.Write($"startup timing: frame shown ms={Environment.TickCount64 - _ctorT0}");
    }

    /// <summary>
    /// 起動の差し替え。入力欄が出た後も、左の列と本文は1秒ほど遅れて
    /// 組み上がる。列が決まり、中身の量が前回の絵に近づいてから外す。
    /// ログインが切れていた回は、古い絵を見せ続けずにすぐ外して捨てる。
    /// </summary>
    async Task WatchStartupFrameAsync(int token, RestoreFrame frame)
    {
        var cover = _titleColor ?? PersistedPageColor() ?? Theme.CBg;
        var goal = 0.7 * (await Task.Run(() => ContentFraction(frame.Png, cover)) ?? 0.1);
        var deadline = Environment.TickCount64 + 25000;
        long settledAt = 0, missingAt = 0;
        while (Environment.TickCount64 < deadline)
        {
            if (token != _frameToken || _frameOverlay is null) return;
            if (_callLayoutEngaged) { HideRestoreFrame("call-layout"); return; }
            if (_webReady && _shown.ChatSettled)
            {
                if (settledAt == 0) settledAt = Environment.TickCount64;
                var probe = await _app.ProbeChatPageAsync();
                var missing = _shown.ChatSettled && (probe is { Composer: false }
                    || !RestoreFrame.SamePage(_web.CoreWebView2.Source, frame.Url));
                if (!missing) missingAt = 0;
                else if (missingAt == 0) missingAt = Environment.TickCount64;
                // 組み立ての途中で入力欄が作り直される回と分けるため、続いた回だけ
                else if (Environment.TickCount64 - missingAt > 800)
                {
                    HideRestoreFrame("other-page");
                    _app.ForgetStartupFrame();
                    return;
                }
                if (!missing && _railFixedLogged && await VisualContentFractionAsync() is { } now && now >= goal)
                { HideRestoreFrame("visual"); return; }
                // 列の無い幅や、本文が前回より短い回
                if (Environment.TickCount64 - settledAt > 4000) { HideRestoreFrame("painted-fallback"); return; }
            }
            await Task.Delay(100);
        }
        if (token == _frameToken) HideRestoreFrame("timeout");
    }

    async Task WatchRestoreFrameAsync(int token, string targetUrl)
    {
        // 戻りの側の見切り（30秒）と同じだけ出す。503 の回は戻りに
        // 8.5秒かかった実測があり、8秒で落とすと最後の数百msだけ
        // 覆いのベタが見えた。本人が触れば入力フックで即座に落ちる
        var deadline = Environment.TickCount64 + 25000;
        var lastVisualAt = 0L;
        var paintedSince = 0L;
        while (Environment.TickCount64 < deadline)
        {
            if (token != _frameToken || _frameOverlay is null) return;
            if (_callLayoutEngaged) { HideRestoreFrame("call-layout"); return; }
            if (!IsActive && !JustShown) { HideRestoreFrame("deactivated"); return; }
            // 描けた合図は戻り先の文書の物だけ数える。遷移前の文書
            // （通話用）の入力欄と rAF で数えると、戻り先が描ける前に
            // 絵が消えて、覆いのベタが間に出てしまう（初回実機で確認）
            if (RestoreFrame.SamePage(_web.CoreWebView2.Source, targetUrl))
            {
                var probe = await _app.ProbeChatPageAsync();
                var painted = probe is { Composer: true, Painted: true };
                if (painted && paintedSince == 0) paintedSince = Environment.TickCount64;
                if (!painted) paintedSince = 0;
                // DOM の合図だけでは早すぎる。入力欄が在って rAF が
                // 回っても、Chromium の合成フレームは数百ms遅れて、
                // 絵を消すとベタ→骨組み→本文と段階で出てしまう
                // （実機の連続撮影で確認）。だから実物の絵も見る。
                // CapturePreview の標本で、ページ色から離れた画素が
                // 1割を超えたら描けたことにする
                if (Environment.TickCount64 - lastVisualAt > 240)
                {
                    lastVisualAt = Environment.TickCount64;
                    var frac = await VisualContentFractionAsync();
                    if (frac is > 0.08 && (painted || Environment.TickCount64 - _frameShownAt > 1500))
                    { HideRestoreFrame("visual"); return; }
                }
                if (painted && Environment.TickCount64 - paintedSince > 4000)
                { HideRestoreFrame("painted-fallback"); return; }
            }
            await Task.Delay(120);
        }
        if (token == _frameToken) HideRestoreFrame("timeout");
    }

    /// <summary>今のページの実物の絵で、ページ色から離れた画素の割合。
    /// 覆いのベタや骨組みだけの間はほぼ0で、本文が出ると跳ねる。
    /// 取れなかった回は null（数えない）。</summary>
    async Task<double?> VisualContentFractionAsync()
    {
        if (_frameCaptureBusy || !_webReady) return null;
        _frameCaptureBusy = true;
        try
        {
            if (await CapturePngAsync() is not { } png) return null;
            if (png.Length < 6000) return 0;
            var cover = _titleColor ?? PersistedPageColor() ?? Theme.CBg;
            // 絵を開いて数えるのは裏で。復帰の直後に画面のスレッドを塞がない
            return await Task.Run(() => ContentFraction(png, cover));
        }
        catch { return null; }
        finally { _frameCaptureBusy = false; }
    }

    static double? ContentFraction(byte[] png, Color cover)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(png); bmp.EndInit(); bmp.Freeze();
        var converted = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        long far = 0, total = 0;
        for (var y = 0; y < converted.PixelHeight; y += 4)
        for (var x = 0; x < converted.PixelWidth; x += 4)
        {
            var i = y * stride + x * 4;
            var d = Math.Abs(pixels[i + 2] - cover.R) + Math.Abs(pixels[i + 1] - cover.G)
                  + Math.Abs(pixels[i] - cover.B);
            total++;
            if (d > 60) far++;
        }
        return total == 0 ? (double?)null : (double)far / total;
    }

    // 出した直後は、トレイの後始末で前面が一瞬よそへ移る。そこで消すと
    // 描ける前のページが見える（2026-12-22 実機、トレイの4回とも62ms以内）
    bool JustShown => Environment.TickCount64 - _frameShownAt < 500;

    void HideRestoreFrame(string reason = "hide")
    {
        if (_frameOverlay is null) return;
        _frameToken++;
        RemoveFrameHooks();
        try { _frameOverlay.Close(); } catch { }
        _frameOverlay = null;
        Log.Write($"restore frame hide reason={reason} source={_frameSource} "
                + $"shownMs={Environment.TickCount64 - _frameShownAt}");
    }

    // ── 入力フック（絵を出した間だけ。本人の操作で即座に差し替える） ──

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    HookProc? _mouseHookProc, _kbdHookProc;
    IntPtr _mouseHook, _kbdHook;

    void InstallFrameHooks()
    {
        RemoveFrameHooks();
        // 窓の外は数えない。トレイの2回目のクリックで消えていた
        var at = PointToScreen(new Point(0, 0));
        var end = PointToScreen(new Point(ActualWidth, ActualHeight));
        _mouseHookProc = (code, w, l) =>
        {
            if (code >= 0 && (int)w is 0x0201 or 0x0204 or 0x0207 or 0x020B or 0x020A or 0x020E
                && Marshal.ReadInt32(l) is var x && Marshal.ReadInt32(l, 4) is var y
                && x >= at.X && x < end.X && y >= at.Y && y < end.Y)
                Dispatcher.BeginInvoke(() => HideRestoreFrame("input"));
            return CallNextHookEx(_mouseHook, code, w, l);
        };
        _kbdHookProc = (code, w, l) =>
        {
            if (code >= 0 && (int)w is 0x0100 or 0x0104)
                Dispatcher.BeginInvoke(() => HideRestoreFrame("input"));
            return CallNextHookEx(_kbdHook, code, w, l);
        };
        var mod = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(14, _mouseHookProc, mod, 0);
        _kbdHook = SetWindowsHookEx(13, _kbdHookProc, mod, 0);
    }

    void RemoveFrameHooks()
    {
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        if (_kbdHook != IntPtr.Zero) { UnhookWindowsHookEx(_kbdHook); _kbdHook = IntPtr.Zero; }
        _mouseHookProc = null; _kbdHookProc = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string? lpModuleName);
}

/// <summary>静止画だけを出すクリック透過の窓。操作は全部下へ通す。</summary>
internal sealed class FrameOverlayWindow : Window
{
    public FrameOverlayWindow(BitmapImage image)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Content = new Image { Source = image, Stretch = System.Windows.Media.Stretch.Fill };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var ex = GetWindowLong(hwnd, -20);
            SetWindowLong(hwnd, -20, ex | 0x00000020 | 0x08000000 | 0x00000080);
        };
    }

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
