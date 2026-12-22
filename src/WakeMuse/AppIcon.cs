using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace WakeMuse;

/// <summary>
/// アプリの印（Assets/wake-muse.ico）。exe と窓は .ico をそのまま使い、
/// トレイだけは状態ごとに描き分ける。聞き取り中は .ico のまま（中心が
/// 青緑）、通話中は中心を菫に、聞いていない回（ミュートと合言葉オフ）は
/// 灰色にして赤い斜線を重ねる。前から使っていた見分け方をそのまま残す。
/// </summary>
static class AppIcon
{
    const string Resource = "WakeMuse.wake-muse.ico";

    public static Icon Tray(bool listening, bool inCall)
    {
        using var stream = Open();
        using var source = new Icon(stream, 32, 32).ToBitmap();
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawImage(source, new Rectangle(0, 0, 32, 32));
            if (!listening)
            {
                using var cut = new Pen(Color.FromArgb(255, 92, 108), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(cut, 6, 26, 26, 6);
            }
        }
        for (var y = 0; y < 32; y++)
        for (var x = 0; x < 32; x++)
        {
            var c = bmp.GetPixel(x, y);
            if (c.A == 0) continue;
            if (!listening)
            {
                // 斜線そのものは赤のまま残す
                if (c.R > 200 && c.G < 140) continue;
                var gray = (byte)(0.3 * c.R + 0.59 * c.G + 0.11 * c.B);
                bmp.SetPixel(x, y, Color.FromArgb(c.A, gray, gray, gray));
            }
            // 中心の青緑だけを菫へ。外側の輪は元から菫なので触らない
            else if (inCall && c.G > c.R + 40 && c.G > c.B)
            {
                // 濃淡は残したまま、輪と同じ菫（#7C6CFF）の色みへ寄せる
                var k = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0;
                bmp.SetPixel(x, y, Color.FromArgb(c.A, (byte)(124 * k), (byte)(108 * k), (byte)(255 * k)));
            }
        }
        var handle = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    /// <summary>窓の題名とタスクバーの絵。WPF の窓は exe のアイコンを自動では使わない。</summary>
    public static System.Windows.Media.ImageSource Window()
    {
        using var stream = Open();
        var frame = System.Windows.Media.Imaging.BitmapFrame.Create(stream,
            System.Windows.Media.Imaging.BitmapCreateOptions.None,
            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    static System.IO.Stream Open() => typeof(AppIcon).Assembly.GetManifestResourceStream(Resource)
        ?? throw new InvalidOperationException("icon resource missing");

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
}
