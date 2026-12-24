using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using WakeMuse.Core;

namespace WakeMuse.Views;

/// <summary>
/// 窓の外回り。Windows 標準の白いタイトルバーを消して、声の状態の点と
/// 題名と窓ボタンだけの帯を自分で描く。ドラッグ移動・最小化・
/// 閉じる（トレイへ隠れる既存の挙動は Window.Closing 側）はそのまま。
///
/// Mica は DWM API を直接叩く（ライブラリは入れない）。効いた環境では
/// 炭色の勾配を少し透かして壁紙の気配を残し、効かない環境
/// （Windows 10 等）では不透明な炭色のまま成立する。どちらになったかは
/// ログに残る。実機での見え方は未確認。
/// </summary>
internal sealed class AuraFrame
{
    public Grid ContentHost { get; } = new();
    /// <summary>
    /// 題名の横の印（管理者モードのチップ、PC操作オフ）。設定へ下げた
    /// スイッチの状態はここで読む。普段は何も出ないので、通常の画面が
    /// 一番静かになる。帯はドラッグ移動の口でもあるため、印は押せない。
    /// </summary>
    public StackPanel Marks { get; } = new()
    {
        Orientation = Orientation.Horizontal, IsHitTestVisible = false,
        VerticalAlignment = VerticalAlignment.Center,
    };
    /// <summary>
    /// 題名の帯の右側、窓ボタンの左に置く操作の置き場（設定の歯車と
    /// トグル類）。下部バーを廃止した分、設定とトグルはここへ寄せた
    /// （2026-12-24 作者）。Marks と違いこちらは押せる。帯のドラッグは
    /// ボタンの側で止める（WindowButton と同じ作法）。設定の窓では
    /// 空のままなので何も出ない。
    /// </summary>
    public StackPanel Controls { get; } = new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(6, 0, 2, 0),
    };
    public TextBlock Status { get; } = new()
    {
        FontSize = 12, Foreground = Theme.Dim, VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        Margin = new Thickness(14, 0, 14, 0),
    };

    readonly Window _window;
    readonly Border _root;
    readonly Ellipse _dot = new() { Width = 9, Height = 9, Fill = Theme.Faint,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) };
    VoiceVisualState _state = VoiceVisualState.Idle;
    Grid? _titleBar;
    TextBlock? _titleName;
    readonly List<Path> _titleGlyphs = new();
    // タイトルの背景は muse.ai の実物へ合わせるので、文字と印の色は
    // 背景の明るさで切り替える。読めていない間は炭色の上の色
    Brush _titleText = Theme.Text, _titleDim = Theme.Dim, _titleHover = Theme.Surface2;
    public Brush TitleDim => _titleDim;

    public AuraFrame(Window window, string title, bool maximizable = true)
    {
        _window = window;
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0,                       // 帯は自分で握る
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(-1),   // 影と Mica の下地。最大化の往復でも WindowChrome が保つ
            UseAeroCaptionButtons = false,
            CornerRadius = new CornerRadius(0),
        });

        // 背景は素の炭色だけ（2026-12-22 作者）。右上・上中央・左下の
        // 発光、窓の縁の色、仕切り線、格子と、飾りは全部引いた。
        // 声の光はオーブの後光（AuraMaterial.DrawOrbHalo）1つが持ち、
        // 寂しくなる分を別の飾りで埋めることもしない。設定の窓も
        // 同じ枠なので、向こうも同じ素の面になる

        var rows = new Grid();
        rows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(52) });
        rows.RowDefinitions.Add(new RowDefinition());
        rows.Children.Add(TitleBar(title, maximizable));
        Grid.SetRow(ContentHost, 1);
        rows.Children.Add(ContentHost);

        var layers = new Grid { ClipToBounds = true };
        layers.Children.Add(rows);
        _root = new Border
        {
            Background = Charcoal(opaque: true),
            // 自前の縁は描かない。角の丸みと影は Windows の分で足りる
            BorderThickness = new Thickness(0),
            Child = layers,
        };
        window.Content = _root;
        window.SourceInitialized += (_, _) => ApplyDwm();
    }

    static LinearGradientBrush Charcoal(bool opaque)
    {
        var a = opaque ? (byte)255 : (byte)206;
        var b = new LinearGradientBrush(
            Theme.WithAlpha(Theme.CBg2, a), Theme.WithAlpha(Theme.CBg, a), 90);
        b.Freeze();
        return b;
    }

    Grid TitleBar(string title, bool maximizable)
    {
        var bar = new Grid { Background = Brushes.Transparent };
        _titleBar = bar;
        for (var i = 0; i < 3; i++)
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(_dot);
        var name = new TextBlock
        {
            Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Text, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 0, 0),
        };
        _titleName = name;
        Grid.SetColumn(name, 1); bar.Children.Add(name);
        Grid.SetColumn(Marks, 2); bar.Children.Add(Marks);
        Grid.SetColumn(Status, 3); bar.Children.Add(Status);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(WindowButton("M4,8 L12,8", () => _window.WindowState = WindowState.Minimized));
        if (maximizable)
        {
            Path? glyph = null;
            var max = WindowButton("M4,4 L12,4 L12,12 L4,12 Z", ToggleMaximized, p => glyph = p);
            _window.StateChanged += (_, _) =>
            {
                if (glyph is not null)
                    glyph.Data = Geometry.Parse(_window.WindowState == WindowState.Maximized
                        ? "M5,3 L13,3 L13,11 L5,11 Z M3,5 L3,13 L11,13"
                        : "M4,4 L12,4 L12,12 L4,12 Z");
            };
            buttons.Children.Add(max);
        }
        buttons.Children.Add(WindowButton("M4,4 L12,12 M12,4 L4,12", () => _window.Close(), close: true));
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        // 操作の上では帯のドラッグを始めない。窓ボタンは自分で押下を
        // 止めているが、Controls の中身（AuraButton やスイッチ）は
        // 押下を素通しするので、止めなければ押すたびにドラッグが
        // 始まり、離す合図がボタンへ届かず全部無反応になる
        // （2026-12-24 実機で判明）
        Controls.MouseLeftButtonDown += (_, e) => e.Handled = true;
        right.Children.Add(Controls);
        right.Children.Add(buttons);
        Grid.SetColumn(right, 4); bar.Children.Add(right);

        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && maximizable) { ToggleMaximized(); return; }
            if (_window.WindowState == WindowState.Maximized) return;
            try { _window.DragMove(); } catch { /* ボタンの上など */ }
        };
        return bar;
    }

    void ToggleMaximized() => _window.WindowState =
        _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    Border WindowButton(string data, Action click, Action<Path>? capture = null, bool close = false)
    {
        var glyph = new Path
        {
            Data = Geometry.Parse(data), Stroke = Theme.Dim, StrokeThickness = 1.2,
            Width = 16, Height = 16, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _titleGlyphs.Add(glyph);
        capture?.Invoke(glyph);
        var b = new Border { Width = 44, Background = Brushes.Transparent, Child = glyph };
        b.MouseEnter += (_, _) =>
        {
            b.Background = close ? Theme.RedLine : _titleHover;
            glyph.Stroke = close ? Brushes.White : _titleText;
        };
        b.MouseLeave += (_, _) => { b.Background = Brushes.Transparent; glyph.Stroke = _titleDim; };
        b.MouseLeftButtonDown += (_, e) => e.Handled = true;   // 帯のドラッグへ渡さない
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    /// <summary>
    /// タイトル帯をページの背景色へ同化させる（2026-12-22 作者
    /// 「タイトル部分とwebviewの背景色を同じにすれば同化する」）。
    /// 色は呼ぶ側がページから読み、遷移やテーマの変化で読み直す。
    /// null は読めなかった回で、素の炭色のままにする。明るい背景では
    /// 題名と窓ボタンと印を暗い側へ切り替える。
    /// </summary>
    public void SetTitleColor(Color? color)
    {
        if (_titleBar is null) return;
        _titleBar.Background = color is { } c ? Theme.Frozen(c) : Brushes.Transparent;
        // 窓の背景自体もページ色へ。速く幅を変えると WebView2 の
        // 描き直しが追いつくまでの間、境目と端にここの色が出る
        // （2026-12-22 作者「勢いよく画面サイズを変えるとチャットと
        // 通話の間に炭色が見える」）
        if (color is { } bg2) _root.Background = Theme.Frozen(bg2);
        var light = color is { } bg
            && 0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B > 140;
        _titleText = light ? Theme.Frozen(Theme.C("#191C24")) : Theme.Text;
        _titleDim = light ? Theme.Frozen(Theme.C("#4A505E")) : Theme.Dim;
        _titleHover = light ? Theme.Frozen(Color.FromArgb(28, 0, 0, 0)) : Theme.Surface2;
        if (_titleName is not null) _titleName.Foreground = _titleText;
        Status.Foreground = _titleDim;
        foreach (var g in _titleGlyphs) g.Stroke = _titleDim;
    }

    /// <summary>
    /// 状態の色は題名の横の点だけへ配る。右上の背景と窓の縁は
    /// もう光らせない（2026-12-22 作者。光源はミュートのオーブ
    /// 1つだけ）。点は発光を持たない9pxの印なので、光源には
    /// ならない。合言葉を拾った瞬間の瞬きもオーブ側へ移した。
    /// </summary>
    public void SetState(VoiceVisualState state)
    {
        if (state == _state) return;
        _state = state;
        _dot.Fill = Theme.Frozen(Theme.StateColor(state));
    }

    // ── DWM ────────────────────────────────────────────────────────────────
    void ApplyDwm()
    {
        try
        {
            var hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, 4);        // IMMERSIVE_DARK_MODE
            var round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, 4);       // WINDOW_CORNER_PREFERENCE
            // Mica は使わない（2026-12-22 作者。背景は素の炭色で、タイトルは
            // ページの背景色へ合わせる。壁紙の気配が混ざると同化が崩れる）
        }
        catch (Exception ex)
        {
            Services.Log.Write("mica: " + ex.Message);
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>
    /// 窓が載っているモニターの作業領域（DIP）。複数モニターで DPI が
    /// 違う回は、窓自身の DPI で直す近似になる。画面端で数ピクセル
    /// ずれる程度で、入らない形にはならない。
    /// </summary>
    public static ExpansionGeometry.Rect WorkArea(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var monitor = MonitorFromWindow(hwnd, 2);   // NEAREST
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var dpi = VisualTreeHelper.GetDpi(window);
                return new ExpansionGeometry.Rect(
                    info.Work.Left / dpi.DpiScaleX, info.Work.Top / dpi.DpiScaleY,
                    (info.Work.Right - info.Work.Left) / dpi.DpiScaleX,
                    (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
            }
        }
        catch { /* 主モニターの作業領域へ落とす */ }
        var a = SystemParameters.WorkArea;
        return new ExpansionGeometry.Rect(a.Left, a.Top, a.Width, a.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
