using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using WakeMuse.Core;
using WakeMuse.Features;
using WakeMuse.Services;

namespace WakeMuse.Views;

/// <summary>
/// 通話の面の静止画。通話ページが行き先のチャットを読み込む間
/// （waitChat）、同じページの絵を面へ重ねて読み込み終わった
/// 見た目にする。絵は全幅で撮った物だけがそのまま重なるので、
/// 寸法が合わない回は出さず、ベタの覆いのまま進む（正本は
/// RestoreFrame.CallPaneMatches）。本物のページは裏で用意され、
/// アバターが出た合図（revealed）・終了・中断で窓側が下ろす。
/// </summary>
public sealed partial class MainWindow
{
    FrameOverlayWindow? _callFrameOverlay;
    long _callFrameShownAt;

    bool IWindowPort.ShowCallFrame(string url) => TryShowCallFrame(url);
    long IWindowPort.CallFrameShownAt => _callFrameShownAt;
    void IWindowPort.HideCallFrame(string reason) => HideCallFrameCore(reason);

    bool TryShowCallFrame(string url)
    {
        _callFrameShownAt = 0;
        if (_callFrameOverlay is not null) return true;
        if (_callWeb is null) return false;
        var frame = _frames.Find(url);
        if (frame is null)
        {
            Log.Write($"call frame show: none page={_app.PageLabel(url)}");
            return false;
        }
        var zoom = _callWeb.ZoomFactor;
        var cssW = zoom > 0.01 ? _callWeb.ActualWidth / zoom : 0;
        if (!RestoreFrame.CallPaneMatches(frame.Width, frame.Height, cssW, _callWeb.ActualHeight))
        {
            Log.Write($"call frame show: size mismatch frame={frame.Width:0}x{frame.Height:0} "
                    + $"cssW={cssW:0} paneH={_callWeb.ActualHeight:0}");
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
            var origin = _callWeb.PointToScreen(new Point(0, 0));
            var overlay = new FrameOverlayWindow(img)
            {
                Left = origin.X, Top = origin.Y,
                Width = _callWeb.ActualWidth, Height = _callWeb.ActualHeight,
            };
            _callFrameOverlay = overlay;
            _callFrameShownAt = Environment.TickCount64;
            overlay.Show();
            Log.Write($"call frame show: page={_app.PageLabel(frame.Url)} "
                    + $"ageMs={Environment.TickCount64 - frame.AtTick}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("call frame show failed: " + ex.Message);
            _callFrameOverlay = null;
            _callFrameShownAt = 0;
            return false;
        }
    }

    void HideCallFrameCore(string reason)
    {
        if (_callFrameOverlay is null) return;
        try { _callFrameOverlay.Close(); } catch { }
        _callFrameOverlay = null;
        // ShownAt は下ろした後も残す。CallSession が revealed の後に
        // 読んで still/stillMs を付けるため
        Log.Write($"call frame hide reason={reason} "
                + $"shownMs={Environment.TickCount64 - _callFrameShownAt}");
    }
}