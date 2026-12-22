using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace WakeMuse.Services;

/// <summary>
/// kind=capture 用の画面撮影。対象は payload の target で選ぶ。
/// 既定はアプリのあるモニター。互換の target 名 launcher も同じ扱い。
/// main = プライマリモニター、all = 全画面結合（仮想デスクトップ全体）、
/// monitor:N = 左端→上端の順で数えた N 番目（0 始まり）のモニター、
/// rect = payload の x/y/w/h で指定した矩形（rect は Capture の rect 引数で渡す）。
/// 座標系は物理ピクセルで、kind=input の絶対座標（仮想デスクトップ基準）と一致する。
/// maxWidth を指定すると、その幅以下に縮小してから返す（転送と読み取りの軽量化）。
/// format に "jpeg" を指定すると JPEG（品質85）で返し、それ以外は PNG。
/// </summary>
public static class ScreenCaptureService
{
    // コーデックの照会はプロセスで1回だけ。撮影のたびに全エンコーダを
    // 列挙する理由は無い。Lazy なのは、JPEG を頼まれない環境で
    // BoundsFor の初回にまでこの確認を持ち込まないためだ
    static readonly Lazy<ImageCodecInfo?> JpegCodec = new(() =>
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid));

    /// <summary>
    /// 撮影が実際に写す矩形。「触ってよい範囲」の申告が、撮る前に
    /// 写り込むウィンドウを数えるために使う。判定と撮影で矩形の
    /// 決め方がずれると、判定を通った絵と違う絵が返る。
    /// </summary>
    public static Rectangle BoundsFor(string? target, IntPtr appWindowHandle, Rectangle? rect = null)
    {
        Rectangle bounds;
        var normalized = (target ?? "app").Trim().ToLowerInvariant();
        if (normalized == "rect" && rect is { Width: > 0, Height: > 0 } specified)
        {
            bounds = specified;
        }
        else if (normalized.StartsWith("monitor:", StringComparison.Ordinal)
                 && int.TryParse(normalized.AsSpan(8), out var monitorIndex))
        {
            var screens = Screen.AllScreens
                .OrderBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToArray();
            bounds = monitorIndex >= 0 && monitorIndex < screens.Length
                ? screens[monitorIndex].Bounds
                : (Screen.PrimaryScreen ?? screens[0]).Bounds;
        }
        else if (normalized.StartsWith("device:", StringComparison.Ordinal)
                 && Screen.AllScreens.FirstOrDefault(s => string.Equals(
                        s.DeviceName, normalized[7..], StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            bounds = named.Bounds;
        }
        else
        {
            switch (normalized)
            {
                case "all":
                    bounds = SystemInformation.VirtualScreen;
                    break;
                case "main":
                case "primary":
                    bounds = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
                    break;
                case "app" when appWindowHandle != IntPtr.Zero:
                    bounds = Screen.FromHandle(appWindowHandle).Bounds;
                    break;
                default:
                    // 既定はアプリのあるモニター。ハンドルが無い場合はプライマリで代用する
                    bounds = appWindowHandle != IntPtr.Zero
                        ? Screen.FromHandle(appWindowHandle).Bounds
                        : (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
                    break;
            }
        }

        return bounds;
    }

    public static (byte[] Bytes, int Width, int Height, string ContentType, string Extension, Rectangle Bounds) Capture(
        string? target, IntPtr appWindowHandle, Rectangle? rect = null,
        int maxWidth = 0, string? format = null)
    {
        var bounds = BoundsFor(target, appWindowHandle, rect);

        // 画面にアルファは無いので24bitで持つ。既定（32bit ARGB）より
        // 確保も符号化の入力も4分の3になる。形式の既定は PNG のまま
        using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
            graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);

        Bitmap final = bitmap;
        Bitmap? resized = null;
        if (maxWidth > 0 && bounds.Width > maxWidth)
        {
            var scale = maxWidth / (double)bounds.Width;
            var newSize = new Size(maxWidth, Math.Max(1, (int)Math.Round(bounds.Height * scale)));
            resized = new Bitmap(newSize.Width, newSize.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(bitmap, new Rectangle(Point.Empty, newSize));
            }

            final = resized;
        }

        try
        {
            using var stream = new MemoryStream();
            string contentType;
            string extension;
            if (string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase))
            {
                var codec = JpegCodec.Value;
                if (codec is not null)
                {
                    using var parameters = new EncoderParameters(1);
                    parameters.Param[0] = new EncoderParameter(Encoder.Quality, 85L);
                    final.Save(stream, codec, parameters);
                }
                else
                {
                    final.Save(stream, ImageFormat.Jpeg);
                }

                contentType = "image/jpeg";
                extension = "jpg";
            }
            else
            {
                final.Save(stream, ImageFormat.Png);
                contentType = "image/png";
                extension = "png";
            }

            return (stream.ToArray(), final.Width, final.Height, contentType, extension, bounds);
        }
        finally
        {
            resized?.Dispose();
        }
    }
}
