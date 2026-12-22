using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WakeMuse.Core;
using WakeMuse.Features;
using WakeMuse.Services;

namespace WakeMuse.Views;

/// <summary>
/// ホームはチャット（WebView）が全幅。通話が始まると窓はそのままで、
/// 左のチャットが半分に縮んで右に通話が出る。終わればチャットが
/// 全幅へ戻る。見えている左は通話でも触らず、右の通話専用が受ける
/// （割り振りは MainWindow.Layout.cs、通話と待機の進め方は Features/）。
/// 下部は A2「オーブ中心」（2026-12-20 作者）。バーは常に窓の
/// 全幅で、左端に歯車、中央にオーブと通話、右端に通話中だけ出る
/// 小さなパネルのアイコン。位置は窓幅だけで決まるので（BarLayout）、
/// 要素の出し入れでも通話の開始と終了でも中央は跳ねない。
/// オーブ自体がミュートボタンになる。ボタンに文字は使わない。
/// 合言葉とPC操作と管理者モードは設定の「操作」へ、緊急停止は
/// トレイの右クリックへ下げた。日常的に触るものと、月に何回も
/// 触らないものを同じ重さで並べると、下部が操作盤になってしまう。
/// 下げた分の状態はタイトル帯の印で読む。
/// 状態の1行はタイトル帯の真ん中に置く。デッキに置くと、出るたびに
/// WebView の高さが変わって通話カードが跳ねるためだ。
/// 説明も注記も ToolTip も置かない。
/// </summary>
public sealed partial class MainWindow : Window, IWindowPort
{
    readonly long _ctorT0 = Environment.TickCount64;
    readonly AppHub _app;
    readonly WebView2 _web = new();
    readonly AuraFrame _frame;
    readonly ColumnDefinition _leftColumn = new();
    readonly ColumnDefinition _rightColumn = new() { Width = new GridLength(0) };
    readonly Grid _callHost = new();
    readonly Border _callPane;
    readonly Grid _leftPane = new();
    readonly AuraButton _callTile = new(BarLayout.CallSize, 24);
    readonly AuraIcon _callIcon = new("phone", 23);
    readonly AuraButton _stopButton = new(BarLayout.StopSize, 17);
    readonly Border _adminChip = new();
    readonly AuraIcon _pcOffMark = new("monitor-off", 19);
    // 下部の並びは窓幅だけで決まる（BarLayout）。バーは常に全幅
    Grid? _bar;
    readonly List<ResizeGrip> _resizeGrips = new();
    AuraButton? _gearButton, _orbButton, _panelButton;
    AuraIcon? _gearIcon;
    // 歯車の場所に縦2段で重ねる土台（上=セッションのトグル、下=歯車）。
    // 歯車の位置と大きさは今まで通りページの列から読んで合わせる
    Border? _gearStack;
    Theme.Switch? _sessionSwitch;
    // 確認中と開閉の途中は、描き直しでスイッチを状態へ戻さない
    bool _sessionSwitchPending;
    // 歯車のホバーの色。ページの明暗から決める薄い色（SyncPageLookAsync）。
    // 塗りの形は RailHoverBrush が中央にベタ単色の円盤で作る（実物計測）
    Color _railHoverColor = Theme.CPanel2;
    double? _railIconCenterX;   // ページの左の列の中心。読めなければ既定の位置
    readonly AuraIcon _panelIcon = new("panel-left", 25);
    // 右の通話専用と共有する環境。同じ UserDataFolder なのでログインが残る
    CoreWebView2Environment? _webEnv;
    Border? _firstRun;
    bool _webReady => _web.CoreWebView2 is not null && _webAttached;
    bool _webAttached;

    AppSettings S => _app.Settings;   // 読むだけ。変えるのは _app の操作

    public MainWindow(AppHub app)
    {
        _app = app;
        app.AttachWindow(this);
        Title = "wake-muse";
        Icon = AppIcon.Window();
        // 幅の上限は置かない。作業領域まで抑えるのと 940 への移行は、
        // 窓が載るモニターが分かってから行う（ApplyStartupGeometry）。
        // 位置の無い回だけ先に広げておく。中央へ置く計算が広い窓で
        // 行われないと、移行後に右へ寄った姿で出てしまう
        var hasPosition = S.WindowLeft is not null && S.WindowTop is not null;
        Width = Math.Max(StartupGeometry.MinWidth,
            !hasPosition && !S.WideLayoutMigrated
                ? Math.Max(S.WindowWidth, CallLayout.DefaultWidth) : S.WindowWidth);
        Height = Math.Min(Math.Clamp(S.WindowHeight, 500, 1200),
            Math.Max(540, SystemParameters.WorkArea.Height - 16));
        // 640 未満は通話中にチャットが自動で畳まれるので、ここはホームの
        // チャットが成り立つ下限だけでいい
        MinWidth = 400; MinHeight = 540;
        if (S.WindowLeft is { } left && S.WindowTop is { } top) { Left = left; Top = top; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Theme.Dark(this);
        _frame = new AuraFrame(this, "wake-muse");

        var root = _frame.ContentHost;
        root.ColumnDefinitions.Add(_leftColumn);
        root.ColumnDefinitions.Add(_rightColumn);
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 左はチャットの列で、通話でも触らない。普段はこの列が全幅、
        // 通話中は残りの幅を受ける。下部は列の中に入れず、窓の
        // 全幅で下に置く。列に入れると通話のたびにバー自体が縮んで、
        // 中央が窓の真ん中から外れる（2026-12-20 作者の指摘）
        var leftPane = _leftPane;
        // WebView は角丸の枠に収める。WPF のクリップは HWND に効かないので、
        // 枠は後ろに置き、WebView 自体を窓リージョンで切る（AuraChrome）
        var webFrame = new Border
        {
            // 窓はタイトルと WebView と下部バーだけ（2026-12-22 作者）。
            // 余白も縁の帯も角丸の枠も、バーとの隙間も無い
            Margin = new Thickness(0),   // バーとの隙間も0（2026-12-22 作者）
            Child = _web,
        };
        var webHost = new Grid();
        webHost.Children.Add(webFrame);
        leftPane.Children.Add(webHost);
        root.Children.Add(leftPane);
        var bar = BuildBar();
        ApplyRailCache();
        Grid.SetRow(bar, 1); Grid.SetColumnSpan(bar, 2);
        root.Children.Add(bar);

        // 右の通話専用。幅0の列でも面自体は出しておく。畳んだ
        // WebView2 は実体が作られず、待機の読み込みが進まないためだ
        _callPane = new Border
        {
            Margin = new Thickness(0),   // バーとの隙間も0（2026-12-22 作者）   // 左右の境目にも帯を残さない
            Child = _callHost,
        };
        Grid.SetColumn(_callPane, 1);
        root.Children.Add(_callPane);

        // WebView2 の高さの左右の端でも幅を変えられるようにする。
        // 余白0の姿では端のマウスを Chromium が全部取るので、
        // WindowChrome の掴み代はタイトルとバーでしか効いていなかった
        // （2026-12-22 作者「アプリの左右幅が可変じゃなくなってる」）。
        // 幅は固定していない。縦線も歯車もページから読み直す作りで、
        // 狭くなって列が消えた回は線も一緒に消える
        foreach (var leftSide in new[] { true, false })
        {
            var grip = new ResizeGrip(this, leftSide);
            Grid.SetRow(grip, 0); Grid.SetColumnSpan(grip, 2);
            root.Children.Add(grip);
            _resizeGrips.Add(grip);
        }

        if (!S.FirstRunDone) ShowFirstRun(webHost);
        _app.Changed += OnAppChanged;
        Closing += OnClosing;
        StateChanged += (_, _) =>
        {
            // 最小化の直後に Normal へ戻すと HWND と状態がずれ、次に開いても
            // 画面外に残る（2026-12-18 実機）。最小化のまま隠す。
            if (WindowState == WindowState.Minimized)
            {
                HideRestoreFrame("minimized");
                if (S.MinimizeToTray) Hide();
                else _app.NoteWindowHidden("minimized");
            }
            // タスクバーから最小化を戻す回は SummonWindow を通らない
            else if (!_ourShow) _app.NoteWindowShown("taskbar");
        };
        IsVisibleChanged += (_, _) =>
        {
            UpdateAura();
            // 隠れたら左右とも通話用へ。マウスで開き直した回は、
            // 覆いの下で元々開いていたページへ戻して出す
            if (!IsVisible) { HideRestoreFrame("hidden"); _app.NoteWindowHidden("hidden"); }
            else
            {
                // 隠れている間はページの組み立ても止まる。列を待つ猶予は出てから数える
                _settledAt = Environment.TickCount64;
                if (!_ourShow) _app.NoteWindowShown("taskbar");
            }
        };
        Activated += (_, _) => _app.NoteWindowActivated();
        Deactivated += (_, _) =>
        {
            if (!JustShown && _frameSource != StartupSource) HideRestoreFrame("deactivated");   // 直後の分は見張りが後で確かめる
            _app.NoteWindowDeactivated();
        };
        SourceInitialized += (_, _) => { ApplyStartupGeometry(); HookSizeMessage(); };
        SizeChanged += OnWindowSizeChanged;
        var startupFrame = _app.LoadStartupFrameAsync();
        Loaded += async (_, _) =>
        {
            _ = ShowStartupFrameAsync(startupFrame);
            await InitWebAsync();
        };
        // 最初の1枚から前回のページの色で描く。固定の炭色で出してから
        // ページを読んで塗り替えると、起動のたびに色が変わって見える
        if (PersistedPageColor() is { } saved) ApplyPageColor(saved, "saved");
        else { ApplyBarColors(); RefreshBar(); }
    }

    /// <summary>
    /// バーの色を合わせる。使い手の設定は1組だけ（テーマ分けはしない。
    /// テーマは使い手が選ぶ物ではないため）。テーマ別だった頃の旧設定が
    /// 残っていれば、ここで今のテーマで効いている分を1組へ移してから
    /// 解決する。描く側は BarPalette から取るだけ。
    /// </summary>
    void ApplyBarColors()
    {
        _app.MigrateBarColors(_voiceStrip.LightBackground);
        BarPalette.Apply(BarColorCatalog.Resolve(S));
    }

    /// <summary>
    /// 歯車のホバーの塗り。muse.ai のサイドバーの実物を画素計測
    /// した形（2026-12-22）: ボタン72×45に対して直径35の円盤が
    /// 中央にベタ単色で付く。計測では円盤の中は単色 #28292B
    /// （背景 #181819 の上）で、縁は約1pxで硬く、グラデーションは
    /// 無かった。滲みを付けた前版は実物と質感が違ったので、単色の
    /// 楕円を描く DrawingBrush にする。色は _railHoverColor（白の
    /// 透過で持つ。実測の効きは背景の上で #28292B になる濃さ）で、
    /// 寸法はホバーのたびに今の大きさで作り直す。
    /// </summary>
    Brush RailHoverBrush(double width, double height)
    {
        var d = BarLayout.HoverDiscDiameter(width, height);
        if (d <= 0) return Brushes.Transparent;
        var fill = new SolidColorBrush(_railHoverColor);
        fill.Freeze();
        var drawing = new GeometryDrawing(fill, null,
            new EllipseGeometry(
                new Point(width / 2, height / 2), d / 2, d / 2));
        drawing.Freeze();
        var b = new DrawingBrush(drawing)
        {
            Viewbox = new Rect(0, 0, width, height),
            ViewboxUnits = BrushMappingMode.Absolute,
            TileMode = TileMode.None,
            Stretch = Stretch.Fill,
        };
        b.Freeze();
        return b;
    }

    UIElement BuildBar()
    {
        // オーブがミュート。硝子の箱は無い。
        // 仕切り線も無く、声の面だけだ。並びは BarLayout が窓幅だけで
        // 決める。左端に歯車、中央にオーブと通話、右端にパネル。
        // 通話かどうかで変わるのはパネルが出るかだけだ
        var deck = new Grid { Height = 73 };   // 詰めたのは WebView との間だけ。下端との隙間は同じ
        _bar = deck;
        deck.Children.Add(_voiceStrip);
        deck.SizeChanged += (_, _) => LayoutBar();

        var gearIcon = new AuraIcon("gear", 23)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        gearIcon.SetBrush(Theme.Dim);
        // 両端の2つはオーブと同じ球の、ほぼ待機の姿。アイコンだけが
        // 浮いていた前の形より押せることが分かるし、中央の3つとは
        // 大きさと色の無さでちゃんと差が付く
        // 歯車だけは球に乗せない（2026-12-22 作者）。上の muse.ai の
        // 列のアイコンは素の線画で、球があると別の物に見える。
        // ホバーも上の列に合わせる（2026-12-22 作者「サイドバーは円で
        // グローが光るのに設定ボタンだけ四角で統一されてない」）。
        // 実物の画素計測では、ホバーは直径35のベタ単色の円盤だった
        // （滲みではない）。中央にその円盤を置く形で、塗りは
        // RailHoverBrush が作る。位置と色と大きさはページから
        // 読んで合わせる（SyncPageLookAsync）
        var gear = new AuraButton(BarLayout.SideHit, 19, gearIcon, ownDisc: false);
        gear.CornerRadius = new CornerRadius(
            BarLayout.HoverRadius(gear.Width, gear.Height));
        _gearIcon = gearIcon;
        gear.MouseEnter += (_, _) => gear.Background =
            RailHoverBrush(gear.Width, gear.Height);
        gear.MouseLeave += (_, _) => gear.Background = Brushes.Transparent;
        _gearButton = gear;
        gear.MouseLeftButtonUp += (_, _) => OpenSettings();

        // セッションのトグル（2026-12-22 作者）。歯車の場所に縦2段で
        // 重ねる。文字のラベルは付けず、トグルスイッチだけ。オンと
        // オフはトラックの色とノブの位置ではっきり違う。オンにする
        // 時だけ確認ダイアログを出し、オフは即効。キャンセルしたら
        // スイッチの見た目も元へ戻す
        var sessionSwitch = new Theme.Switch { IsOn = _app.State.SessionOpen };
        sessionSwitch.HorizontalAlignment = HorizontalAlignment.Center;
        _sessionSwitch = sessionSwitch;
        sessionSwitch.Changed += on =>
        {
            _sessionSwitchPending = true;
            if (on)
            {
                if (!SessionConfirm.Show(this))
                {
                    sessionSwitch.IsOn = false;
                    _sessionSwitchPending = false;
                }
                else _ = FinishSessionSwitchAsync(true);
            }
            else _ = FinishSessionSwitchAsync(false);
        };
        var stackRows = new Grid { Width = BarLayout.SideHit, Height = 73 };
        stackRows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(29) });
        stackRows.RowDefinitions.Add(new RowDefinition());
        sessionSwitch.VerticalAlignment = VerticalAlignment.Bottom;
        stackRows.Children.Add(sessionSwitch);
        gear.HorizontalAlignment = HorizontalAlignment.Center;
        gear.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetRow(gear, 1);
        stackRows.Children.Add(gear);
        var gearStack = new Border { Child = stackRows, Width = BarLayout.SideHit, Height = 73 };
        _gearStack = gearStack;
        deck.Children.Add(gearStack);

        // オーブ自体がミュートボタン。球は VoiceStrip が描くので、ここは
        // 透明な当たり判定だけ。マイクの絵は置かない（2026-12-22 作者）。
        // 左の音声入力もマイクの絵で、質感を揃えたら役割まで同じに
        // 見えてしまった。オーブは聞いている状態を色と発光で
        // 出す物なので、絵が無くても意味が立つ。マイクの絵を持つのは
        // 音声入力だけにして、ミュート中は球自体が暗い赤に沈む
        var orb = new AuraButton(BarLayout.OrbHit, VoiceStrip.OrbRadius,
            ownDisc: false);
        orb.InteractionChanged = _voiceStrip.SetInteraction;
        _orbButton = orb;
        orb.MouseLeftButtonUp += (_, _) =>
        {
            // 通話中は公式のマイクボタンを押す。アプリ側のミュートは
            // 合言葉の取得を止める分で、通話のマイクには効かない
            var s = _app.State;
            if (s.CallActive) _app.ToggleCallMute();
            else if (!s.CallStarting) _app.ToggleMute();
        };
        deck.Children.Add(orb);

        // 中央の左が音声入力、真ん中がオーブ（ミュート）、右が通話。
        // 音声入力は Muse が喋らない文字の入力で、状態はボタンの顔で読む
        deck.Children.Add(BuildDictationButton());

        _callIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _callIcon.VerticalAlignment = VerticalAlignment.Center;
        _callTile.AddContent(_callIcon);
        _callTile.MouseLeftButtonUp += (_, _) =>
        { if (!S.Muted || _app.State.CallBusy) _app.ToggleCall("tap"); };
        deck.Children.Add(_callTile);

        // 緊急停止はトレイの右クリックが本籍で、ここにはジョブが動いて
        // いる間だけ出る。詰まったときにトレイまで行く手間と、普段の
        // 薄さの釣り合いを取った形だ。押す中身はトレイと同じ緊急停止
        var stopSquare = new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(2),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _stopButton.AddContent(stopSquare);
        // ジョブが動いている間だけ出る分だが、赤い球に白い四角で
        // 録音中の音声入力と同じ言語にしておく。呼吸はさせない。
        // 長いジョブの間ずっと明滅する赤は、警告ではなく邪魔になる
        _stopButton.SetFace(BarPalette.JobStop);
        _stopButton.Visibility = Visibility.Collapsed;
        _stopButton.MouseLeftButtonUp += (_, _) => _app.EmergencyStop();
        deck.Children.Add(_stopButton);

        // 通話中だけ右端に出るパネル。畳むのは左のチャットで、開いて
        // いれば左の部屋が塗られて、畳んでいれば輪郭だけが暗く残る。
        // 通話の上には置けない（WebView が常に最前面で、WPF の要素は
        // その下に隠れる）ので、バーの右端が置き場になる。開始中は
        // 出さない。接続の途中で畳めると右の幅が変わってしまう
        _panelIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _panelIcon.VerticalAlignment = VerticalAlignment.Center;
        _panelButton = new AuraButton(BarLayout.SideHit, 19, _panelIcon);
        _panelButton.Visibility = Visibility.Collapsed;
        _panelButton.MouseLeftButtonUp += (_, _) => ToggleChatPane();
        deck.Children.Add(_panelButton);

        BuildTitleMarks();
        return deck;
    }

    /// <summary>
    /// タイトル帯の印。設定へ下げたスイッチの状態は
    /// ここで読む。管理者モードは入っていることを忘れるのが一番悪いので
    /// 文字つきのチップで目立たせ、PC操作は切れているときだけ暗い
    /// モニターを出す。普段は何も出ない。
    /// </summary>
    void BuildTitleMarks()
    {
        var shield = new AuraIcon("shield", 17)
            { VerticalAlignment = VerticalAlignment.Center };
        shield.SetBrush(Theme.Amber);
        var adminText = new TextBlock
        {
            Text = "管理者", FontSize = 11.5, FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Amber, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0),
        };
        var chipInside = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(10, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        chipInside.Children.Add(shield);
        chipInside.Children.Add(adminText);
        _adminChip.Height = 24;
        _adminChip.CornerRadius = new CornerRadius(12);
        _adminChip.Background = Theme.Frozen(Theme.Mix(Theme.CBg, Theme.CAmber, 0.22));
        _adminChip.BorderBrush = Theme.Frozen(Theme.WithAlpha(Theme.CAmber, 190));
        _adminChip.BorderThickness = new Thickness(1);
        _adminChip.Margin = new Thickness(14, 0, 0, 0);
        _adminChip.Child = chipInside;
        _adminChip.Visibility = Visibility.Collapsed;
        _frame.Marks.Children.Add(_adminChip);

        _pcOffMark.SetBrush(Theme.Faint);
        _pcOffMark.Margin = new Thickness(14, 0, 0, 0);
        _pcOffMark.VerticalAlignment = VerticalAlignment.Center;
        _pcOffMark.Visibility = Visibility.Collapsed;
        _frame.Marks.Children.Add(_pcOffMark);
    }

    // 最後に届いた状態。描き続ける所（秒数、バーの滑り）はこれを読む
    AppState _shown = new();

    void OnAppChanged(AppPart part)
    {
        if (part != AppPart.Voice) _shown = _app.State;
        switch (part)
        {
            case AppPart.Dictation: OnDictationChanged(); break;
            case AppPart.Voice: UpdateAura(); break;
            case AppPart.Listening: break;
            case AppPart.ChatPage: OnChatPageChanged(); break;
            case AppPart.CallPane:
                if (_app.State.CallPaneOpen) PrepareCallLayout(); else ExitCallLayout();
                break;
            default: RefreshBar(); break;
        }
    }

    public void RefreshBar()
    {
        var s = _shown = _app.State;
        // 通話の顔。色は BarPalette（表は docs/bar-colors.md）。菫は
        // 相手の声の色で、待機の強さは音声入力と揃えてある。
        // 待機中は菫に取る形の受話器、開始中は同じ菫で
        // 呼吸して受話器が揺れ、通話中は赤に置く形。色だけでも
        // 形だけでも読める。オーブの Energy 1 には届かせない
        var callBlocked = s.Muted && !s.CallBusy;
        _callTile.SetFace(
            s.CallActive ? BarPalette.CallActive
            : s.CallStarting ? BarPalette.CallStarting
            : callBlocked ? BarPalette.Blocked
            : BarPalette.CallIdle,
            pulse: s.CallStarting);
        _callTile.InteractionEnabled = !callBlocked;
        _callTile.Cursor = callBlocked ? Cursors.Arrow : Cursors.Hand;
        _callIcon.SetBrush(callBlocked ? Theme.Faint : Brushes.White);
        _callIcon.SetPhonePose(inCall: s.CallActive, ringing: s.CallStarting);
        // オーブの印。通話中は公式側のミュート、それ以外はアプリ側
        var micOff = s.CallActive ? s.CallMuted == true : s.Muted;
        _voiceStrip.MicOff = micOff;
        _adminChip.Visibility = s.AdminMode ? Visibility.Visible : Visibility.Collapsed;
        if (!_sessionSwitchPending && _sessionSwitch is not null && _sessionSwitch.IsOn != s.SessionOpen)
            _sessionSwitch.IsOn = s.SessionOpen;
        _pcOffMark.Visibility = s.PcOn ? Visibility.Collapsed : Visibility.Visible;
        _stopButton.Visibility = s.JobActive ? Visibility.Visible : Visibility.Collapsed;
        _frame.Status.Text = s.StatusLine;
        RefreshDictation();   // ミュートと通話で押せない顔に変わる
        LayoutBar();   // パネルの出入りと塗り。位置自体は幅でしか変わらない
        UpdateAura();
    }

    async Task FinishSessionSwitchAsync(bool on)
    {
        try { await _app.SetSessionAsync(on); }
        finally
        {
            _sessionSwitchPending = false;
            RefreshBar();
        }
    }

    /// <summary>トレイから。オンの時だけ確認を出す決めはメインウィンドウと同じ。</summary>
    public async Task ToggleSessionAsync()
    {
        if (_app.State.SessionOpen) await _app.SetSessionAsync(false);
        else if (SessionConfirm.Show(this)) await _app.SetSessionAsync(true);
        else RefreshBar();
    }

    void ShowFirstRun(Grid root)
    {
        var panel = new StackPanel { Margin = new Thickness(32), VerticalAlignment = VerticalAlignment.Center };
        var orb = new VoiceStrip { Margin = new Thickness(0, 0, 0, 18) };
        orb.SetState(VoiceVisualState.Listening);
        panel.Children.Add(orb);
        panel.Children.Add(Theme.Label("「ミューズ」と言ってみてください", 22, bold: true));
        var later = Theme.Button("あとで設定する");
        later.Margin = new Thickness(0, 24, 0, 0);
        later.HorizontalAlignment = HorizontalAlignment.Left;
        later.Click += (_, _) => FinishFirstRun();
        panel.Children.Add(later);
        // WebView2 は HWND なので重ねた要素はその下に隠れる。案内の間は畳む。
        // 下部は出したまま（ミュートと設定は初回でも触れる）
        _web.Visibility = Visibility.Collapsed;
        _firstRun = new Border { Child = panel };
        root.Children.Add(_firstRun);
    }

    public bool FirstRunVisible => _firstRun is { Visibility: Visibility.Visible };
    public void FinishFirstRun()
    {
        if (_firstRun is not null) _firstRun.Visibility = Visibility.Collapsed;
        _web.Visibility = Visibility.Visible;
        if (!S.FirstRunDone) _app.Edit(s => s.FirstRunDone = true);
    }

    async Task InitWebAsync()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.WebViewData);
            var loadedMs = Environment.TickCount64 - _ctorT0;
            _webEnv = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewData);
            var envMs = Environment.TickCount64 - _ctorT0;
            await _web.EnsureCoreWebView2Async(_webEnv);
            var core = _web.CoreWebView2;
            _app.AttachChatPage(core, () => _web.ZoomFactor);
            _webAttached = true;
            // 前回の色が無い初回だけ、下地を炭色に。白い下地のままだと、
            // ページが描ける前の一瞬だけでも白く瞬く
            if (!_pageColorApplied)
                _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(11, 13, 18);
            // 列の位置を読むのは、ページが描けた合図（AppPart.ChatPage）が
            // 来てから。描ける前に読むと必ず空振りする
            Log.Write($"startup timing: webview-ready ms={Environment.TickCount64 - _ctorT0} (window={loadedMs} env={envMs})");
            // タイトル帯の色はページの実物から読む。見えている間だけ
            // 数秒ごとに、色と姿の要約だけを軽く読み直す。テーマの切替と
            // 一覧の開け閉めはこれで気付き、線の探索は変わった回だけ走る
            var titleTimer = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromSeconds(2) };
            titleTimer.Tick += (_, _) => { _ = SyncPageLookAsync(scan: false, "tick"); };
            titleTimer.Start();
            // ページが最後まで描けない回でも、設定とスイッチには触れるように
            var gearTimer = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromSeconds(15) };
            gearTimer.Tick += (_, _) => { gearTimer.Stop(); RevealGear(); };
            gearTimer.Start();
            _app.OpenFirstPage();
        }
        catch (Exception ex)
        {
            Log.Write("webview2 unavailable: " + ex.Message);
            _app.NoteWebViewMissing();
            RevealGear();
        }
    }

    bool _railSyncBusy, _railScanAgain;
    readonly RailSyncGate _railGate = new();
    System.Windows.Threading.DispatcherTimer? _railRetryTimer;
    long _settledAt;
    // 起動から線が決まるまでの内訳と、軽い読みの所要（ログ用）
    int _railSkipped, _railMissed, _lightReads;
    long _lightMs, _lightMaxMs;
    bool _railFixedLogged;
    /// <summary>
    /// 前回読めた列の姿を、起動直後のバーへ最初から置く。ページの
    /// 描画を待ってから置き直すと、バーが1回描かれてからもう一度
    /// 描き直される（2026-12-22 作者）。前回の値が無い初回だけ、
    /// 歯車と線は分かるまで出さない。間違った位置に出してから
    /// 動かすより、遅れて正しい位置に出る方が違和感が小さい。
    /// </summary>
    void ApplyRailCache()
    {
        if (S.RailX <= 0) { if (_gearStack is not null) _gearStack.Visibility = Visibility.Collapsed; return; }
        // 前の版は透明度を落として保存していて、薄い線が真っ白で残っている。
        // その値だけは実物の濃さ（12%）へ読み替える
        Color Pc(string v) => ColorConverter.ConvertFromString(v) is not Color c ? Colors.Transparent
            : c == Colors.White || c == Colors.Black ? Color.FromArgb(31, c.R, c.G, c.B) : c;
        try
        {
            _voiceStrip.RailLine = (S.RailX, Math.Max(1, S.RailW), Pc(S.RailColor));
            if (S.ListX > 0) _voiceStrip.ListLine = (S.ListX, Math.Max(1, S.ListW), Pc(S.ListColor));
            if (S.RailIconCx > 0)
            {
                _railIconCenterX = S.RailIconCx; if (_gearIcon is not null && S.RailIconSize is > 12 and < 34) { var k = (S.RailIconSize + 1.8) / 21.7; _gearIcon.LayoutTransform = new System.Windows.Media.ScaleTransform(k, k); _gearIcon.SetStrokeThickness(1.9); }
                _railXShown = _railXTarget = S.ListX > 0 ? S.ListX : S.RailX;
                // 歯車の大きさと色も、上の列の実物（72×54、暗い側は白）で始める
                if (_gearButton is not null) SizeGear(72, 54);
                if (PersistedPageColor() is { } pc && !IsLight(pc)) _gearIcon?.SetBrush(Brushes.White);
                LayoutBar();
            }
        }
        catch { if (_gearStack is not null) _gearStack.Visibility = Visibility.Collapsed; }
    }

    /// <summary>初回だけ隠していた歯車とスイッチを出す。位置が分かった所か、
    /// 分からないと決まった所で呼ぶ。</summary>
    void RevealGear()
    {
        if (_gearStack is { Visibility: not Visibility.Visible }) _gearStack.Visibility = Visibility.Visible;
    }

    void OnChatPageChanged()
    {
        if (!_shown.ChatSettled) { _railRetryTimer?.Stop(); return; }
        _settledAt = Environment.TickCount64;
        _railGate.OnSettled();
        _ = SyncPageLookAsync(scan: true, "settled");
    }

    void RetryRailSoon()
    {
        if (_railRetryTimer is null)
        {
            _railRetryTimer = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(600) };
            _railRetryTimer.Tick += (_, _) =>
            { _railRetryTimer!.Stop(); _ = SyncPageLookAsync(scan: true, "retry"); };
        }
        // 描けた直後は列が後から出るので、細かく見て早く決める
        _railRetryTimer.Interval = TimeSpan.FromMilliseconds(
            Environment.TickCount64 - _settledAt < RailSyncGate.GraceMs ? 250 : 600);
        _railRetryTimer.Stop(); _railRetryTimer.Start();
    }

    void SizeGear(double width, double height)
    {
        if (_gearButton is null) return;
        _gearButton.Width = width;
        _gearButton.Height = height;
        // 面の角丸も寸法に追従させる。ホバーの円の塗りは
        // ホバーのたびに今の寸法で作り直す（RailHoverBrush）
        // ので、そちらはここで触らなくても正円のまま保たれる
        _gearButton.CornerRadius = new CornerRadius(BarLayout.HoverRadius(width, height));
    }

    static bool IsLight(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B > 140;

    void SaveRailCache()
    {
        var r = _voiceStrip.RailLine; var l = _voiceStrip.ListLine;
        if (r is null) return;
        // 保存の形は #RRGGBB のまま。透ける線は、ページの色に重ねた後の
        // 見える色で残す。透明度を落とすだけだと、次の起動で真っ白になる
        var under = _titleColor ?? PersistedPageColor() ?? Theme.CBg;
        string Cs(Color c)
        {
            byte On(byte top, byte bottom) => (byte)Math.Round(bottom + (top - bottom) * c.A / 255.0);
            return $"#{On(c.R, under.R):X2}{On(c.G, under.G):X2}{On(c.B, under.B):X2}";
        }
        var dirty = Math.Abs(S.RailX - r.Value.X) > 0.6 || Math.Abs(S.ListX - (l?.X ?? 0)) > 0.6
            || Math.Abs(S.RailIconCx - (_railIconCenterX ?? 0)) > 0.6
            || S.RailColor != Cs(r.Value.Color) || (l is not null && S.ListColor != Cs(l.Value.Color));
        if (!dirty) return;
        _app.Edit(s =>
        {
            s.RailX = r.Value.X; s.RailW = r.Value.Width; s.RailColor = Cs(r.Value.Color);
            s.ListX = l?.X ?? 0; s.ListW = l?.Width ?? 0; s.ListColor = l is null ? "" : Cs(l.Value.Color);
            s.RailIconCx = _railIconCenterX ?? 0;
        });
    }

    // 2秒ごとに読む分。色と、列や一覧の出入りが分かる要約だけ
    const string PageLookJs = """
        (() => {
          const opaque = c => c && !/rgba\(\s*0\s*,\s*0\s*,\s*0\s*,\s*0\s*\)|transparent/.test(c);
          let bg = '';
          for (const el of [document.body, document.documentElement]) {
            if (!el) continue;
            const c = getComputedStyle(el).backgroundColor;
            if (opaque(c)) { bg = c; break; }
          }
          // 高さは入れない。返事が流れている間ずっと変わる物が混ざる
          const box = el => { const r = el.getBoundingClientRect();
            return el.tagName + Math.round(r.left) + '+' + Math.round(r.width); };
          const parts = [innerWidth, bg];
          for (const el of [...document.querySelectorAll('nav,aside')].slice(0, 12)) parts.push(box(el));
          const edge = document.elementFromPoint(4, innerHeight * 0.6);
          if (edge) parts.push(box(edge));
          return JSON.stringify({ bg, sig: parts.join('|') });
        })()
        """;

    // 線と列を探す分。重いので、描けた後と姿が変わった回だけ走らせる
    const string RailScanJs = """
        (() => {
          const opaque = c => c && !/rgba\(\s*0\s*,\s*0\s*,\s*0\s*,\s*0\s*\)|transparent/.test(c);
          let bg = '';
          for (const el of [document.body, document.documentElement]) {
            if (!el) continue;
            const c = getComputedStyle(el).backgroundColor;
            if (opaque(c)) { bg = c; break; }
          }
          // 左の列は線から探さない。2026-12-22 の実機で、線を
          // border-right と決め打ちした探索が railX=0 のまま
          // 一度も当たらず、コードはあるのに絵は既定の姿だった。
          // 先に左端のアイコン列そのものを見つけ、その右で
          // 縦に走る線を、右の縁・左の縁・細い要素のどれでも受ける
          const med = a => { if (!a.length) return 0;
            const b = [...a].sort((x, y) => x - y); return b[b.length >> 1]; };
          const icons = [];
          for (const b of document.querySelectorAll('button,a')) {
            const svg = b.querySelector('svg'); if (!svg) continue;
            const r = b.getBoundingClientRect(), g = svg.getBoundingClientRect();
            const cx = g.left + g.width / 2;
            if (g.width < 12 || g.width > 32 || g.height < 12 || g.height > 32
                || cx < 10 || cx > 100 || r.width < 20 || r.height < 20
                || r.height > 80 || g.top < -4 || g.top > innerHeight) continue;
            icons.push({ b, svg, cx, r, g });
          }
          // 同じ列に居る物だけ残す。入力欄の＋のような、左寄りだが
          // 列ではないアイコンを中央値の近さで落とす
          let iconCx = med(icons.map(i => i.cx));
          const col = icons.filter(i => Math.abs(i.cx - iconCx) < 14);
          if (col.length < 3) col.length = 0;
          iconCx = med(col.map(i => i.cx));
          const colors = {};
          for (const i of col) { const c = getComputedStyle(i.svg).color;
            colors[c] = (colors[c] || 0) + 1; }
          const iconColor = Object.entries(colors)
            .sort((a, b) => b[1] - a[1])[0]?.[0] || '';
          // svg の箱は余白込みで、実機では29.3だった。描かれて
          // いる絵は20ほどで、箱に合わせると歯車だけが大きい。
          // getBBox を表示の倍率へ直して実寸を取る
          for (const i of col) {
            i.glyph = i.g.width; i.stroke = 0;
            try {
              const bb = i.svg.getBBox(), vb = i.svg.viewBox?.baseVal;
              if (bb.width > 0 && vb && vb.width > 0)
                i.glyph = Math.max(bb.width, bb.height) * i.g.width / vb.width;
              const path = i.svg.querySelector('path,circle,rect,line,polyline');
              i.stroke = parseFloat(i.svg.getAttribute('stroke-width'))
                || (path ? parseFloat(getComputedStyle(path).strokeWidth) : 0) || 0;
              if (vb && vb.width > 0 && i.stroke) i.stroke *= 24 / vb.width;
            } catch { }
          }
          const iconSize = med(col.map(i => i.glyph));
          const btnW = med(col.map(i => i.r.width));
          const btnH = med(col.map(i => i.r.height));
          const iconStroke = med(col.map(i => i.stroke).filter(v => v > 0));
          // 線の候補: アイコンの祖先、その兄弟、列の右の数点に
          // 居る物とその祖先。文書全体は走査しない
          const cand = new Set();
          const addUp = el => { for (let e = el; e && e !== document.body; e = e.parentElement) {
              cand.add(e);
              if (e.parentElement && e.parentElement.children.length <= 40)
                for (const s of e.parentElement.children) cand.add(s);
            } };
          for (const i of col) addUp(i.b);
          if (col.length) for (const x of [4, iconCx, iconCx + 20, iconCx + 34,
                iconCx + 38, iconCx + 60, iconCx + 120, iconCx + 220, iconCx + 320, iconCx + 430])
            for (const y of [innerHeight * 0.3, innerHeight * 0.6])
              for (const el of document.elementsFromPoint(x, y)) addUp(el);
          // 線は2本ある。左端の列の線と、広い窓で出るサイド
          // チャット一覧の線だ。どちらもバーへ連続させる
          // （2026-12-22 作者）。候補を全部集めて、列のすぐ右と
          // 一覧の幅だけ離れた所から1本ずつ選ぶ
          const lines = [];
          const consider = (x0, w, c, h, how) => {
            if (!col.length || w < 0.5 || w > 3 || h < innerHeight * 0.5
                || x0 < iconCx + 10 || x0 > iconCx + 560 || !opaque(c)) return;
            lines.push({ x: x0 + w, w, bc: c, h, how });
          };
          for (const el of cand) {
            const r = el.getBoundingClientRect();
            if (r.height < innerHeight * 0.5 || r.width <= 0) continue;
            const st = getComputedStyle(el);
            const brw = parseFloat(st.borderRightWidth) || 0;
            if (st.borderRightStyle !== 'none')
              consider(r.right - brw, brw, st.borderRightColor, r.height, 'borderR');
            const blw = parseFloat(st.borderLeftWidth) || 0;
            if (st.borderLeftStyle !== 'none')
              consider(r.left, blw, st.borderLeftColor, r.height, 'borderL');
            if (r.width <= 3) consider(r.left, r.width, st.backgroundColor, r.height, 'thin');
            for (const ps of ['::before', '::after']) {
              const q = getComputedStyle(el, ps);
              if (!q || q.content === 'none' || q.content === 'normal') continue;
              const qw = parseFloat(q.width) || 0, qh = parseFloat(q.height) || 0;
              const ql = parseFloat(q.left), qr = parseFloat(q.right);
              if (qw > 0 && qw <= 3 && qh >= innerHeight * 0.5)
                consider(Number.isFinite(ql) ? r.left + ql
                  : Number.isFinite(qr) ? r.right - qr - qw : -999,
                  qw, q.backgroundColor, qh, ps);
            }
          }
          const pick = (lo, hi) => lines
            .filter(l => l.x >= lo && l.x <= hi)
            .sort((a, b) => (b.h - a.h) || (a.x - b.x))[0] || null;
          const rail = pick(iconCx + 10, iconCx + 110);
          let list = rail ? pick(rail.x + 140, rail.x + 480) : null;
          // 一覧の右の線は border ではない（2026-12-22 実機。
          // NAV 72,0 240x688 で border-s だけ、右端312の線は
          // 別の描き方）。線を探すより一覧そのものを探す方が確かで、
          // 色は左の線と同じ区切り色を使う
          if (rail && !list) for (const el of document.querySelectorAll('nav,aside')) {
            const r = el.getBoundingClientRect();
            if (Math.abs(r.left - (rail.x - rail.w)) <= 3 && r.width >= 140
                && r.width <= 480 && r.height >= innerHeight * 0.5) {
              const st = getComputedStyle(el);
              list = { x: r.right, w: 1, bc: st.borderLeftColor || rail.bc,
                h: r.height, how: 'nav' };
              break;
            }
          }
          // 当たらなかった回に実機へ戻らずに割れるよう、列の右に
          // 居る物の要約を残す。本文も題名も入れない
          let diag = '';
          if (col.length && !list) {
            const seen = new Set(), parts = [];
            for (const x of [200, 300, 338, 345, 400])
              for (const el of document.elementsFromPoint(x, innerHeight / 2)) {
                if (seen.has(el)) continue; seen.add(el);
                const r = el.getBoundingClientRect(), st = getComputedStyle(el);
                if (r.height < 300) continue;
                parts.push(el.tagName + ' ' + Math.round(r.left) + ',' + Math.round(r.top)
                  + ' ' + Math.round(r.width) + 'x' + Math.round(r.height)
                  + ' bl=' + st.borderLeftWidth + '/' + st.borderLeftColor
                  + ' br=' + st.borderRightWidth + '/' + st.borderRightColor
                  + ' bg=' + st.backgroundColor + ' sh=' + String(st.boxShadow).slice(0, 60)
                  + ' cls=' + String(el.className || '').slice(0, 90));
              }
            diag = parts.slice(0, 14).join(' | '); }
          diag = 'lines=' + lines.map(l=>Math.round(l.x)+'/'+l.how+'/'+Math.round(l.h)+'/'+l.bc).join(',') + ' ' + diag; if(false){
          }
          return JSON.stringify({ bg, railX: rail ? rail.x : 0,
            railW: rail ? rail.w : 0, railColor: rail ? rail.bc : '',
            railHow: rail ? rail.how : '', listX: list ? list.x : 0, listW: list ? list.w : 0, listColor: list ? list.bc : '', listHow: list ? list.how : '', icons: col.length, diag,
            iconDiag: col.map(i => Math.round(i.cx) + '@' + Math.round(i.g.top)
              + ' svg' + i.g.width.toFixed(1) + ' glyph' + i.glyph.toFixed(1)
              + ' btn' + Math.round(i.r.width) + 'x' + Math.round(i.r.height)
              + ' sw' + i.stroke.toFixed(2)).join(' '),
            iconCx, iconColor, iconSize, iconStroke, btnW, btnH, vw: innerWidth });
        })()
        """;

    async Task<JsonDocument> ReadPageAsync(string script) => JsonDocument.Parse(
        JsonSerializer.Deserialize<string>(await _web.CoreWebView2.ExecuteScriptAsync(script)) ?? "{}");

    /// <summary>
    /// ページの色と列の位置をバーへ合わせる。遷移中と読み直しの間は
    /// 何も読まず、バーは今の姿のまま置く。
    /// </summary>
    /// <param name="scan">線の探索まで行う。false の回は、姿が変わっていたときだけ行う。</param>
    async Task SyncPageLookAsync(bool scan, string reason)
    {
        if (!_webReady || HiddenNow) return;
        if (!_shown.ChatSettled) { _railSkipped++; return; }
        if (_railSyncBusy) { _railScanAgain |= scan; return; }
        _railSyncBusy = true;
        try
        {
            var t0 = Environment.TickCount64;
            if (!scan)
            {
                using var light = await ReadPageAsync(PageLookJs);
                NoteLightRead(Environment.TickCount64 - t0);
                if (!_shown.ChatSettled) return;   // 読んでいる間に動き始めた
                ApplyPageColor(light.RootElement.GetProperty("bg").GetString() ?? "");
                if (!_railGate.ShouldScan(light.RootElement.GetProperty("sig").GetString() ?? "")) return;
                reason = "changed"; t0 = Environment.TickCount64;
            }
            using var doc = await ReadPageAsync(RailScanJs);
            if (!_shown.ChatSettled) return;
            var ms = Environment.TickCount64 - t0;
            ApplyPageColor(doc.RootElement.GetProperty("bg").GetString() ?? "");
            ApplyRail(doc.RootElement, reason, ms);
        }
        catch { /* 遷移の最中。次の周期で読める */ }
        finally
        {
            _railSyncBusy = false;
            if (_railScanAgain) { _railScanAgain = false; _ = SyncPageLookAsync(scan: true, "again"); }
        }
    }

    // 軽い読みは最初の30秒と、その後は5分ごとに1行だけまとめる
    void NoteLightRead(long ms)
    {
        _lightReads++; _lightMs += ms; _lightMaxMs = Math.Max(_lightMaxMs, ms);
        if (_lightReads != 15 && _lightReads % 150 != 0) return;
        Log.Write($"page look: reads={_lightReads} avgMs={(double)_lightMs / _lightReads:0.#} maxMs={_lightMaxMs}");
    }

    void ApplyRail(JsonElement root, string reason, long ms)
    {
        string J(string n) => root.TryGetProperty(n, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        double N(string n) => root.TryGetProperty(n, out var v)
            && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        Color? Parse(string text)
        {
            var mm = System.Text.RegularExpressions.Regex.Match(text,
                @"rgba?\((\d+)\D+(\d+)\D+(\d+)(?:\D+([\d.]+))?\)");
            if (!mm.Success) return null;
            var alpha = mm.Groups[4].Success && double.TryParse(mm.Groups[4].Value,
                System.Globalization.CultureInfo.InvariantCulture, out var av) ? av : 1;
            return Color.FromArgb((byte)Math.Clamp(alpha * 255, 0, 255),
                byte.Parse(mm.Groups[1].Value), byte.Parse(mm.Groups[2].Value),
                byte.Parse(mm.Groups[3].Value));
        }
        var railX = N("railX");
        var apply = _railGate.Judge(railX > 0, listLost: _voiceStrip.ListLine is not null && N("listX") <= 0,
            N("vw"), Environment.TickCount64 - _settledAt);
        if (railX <= 0) _railMissed++;
        // 掴んで変えている間は続けて走るので残さない
        if (reason != "resize")
            Log.Write($"rail scan ({reason}): ms={ms} rail={railX:0.#} list={N("listX"):0.#} {(apply ? "applied" : "held")}");
        // 読めなかっただけの回は今の姿のまま置き、少し後に探し直す
        if (!apply) { RetryRailSoon(); return; }
        // 縦の線と歯車の寄せ。列が無いと決まった回は線を消し、歯車は既定へ
        _voiceStrip.RailLine = railX > 0 && Parse(J("railColor")) is { } rc
            ? (railX, Math.Max(1, N("railW")), rc) : null;
        _voiceStrip.ListLine = N("listX") > 0 && Parse(J("listColor")) is { } lc
            ? (N("listX"), Math.Max(1, N("listW")), lc) : null;
        _railIconCenterX = N("iconCx") > 0 ? N("iconCx") : null;
        // 設定ボタン自体の大きさも上の列と揃える。列が無い回は
        // 左端からの距離を保つ既定の位置と大きさに戻す
        if (_gearButton is not null)
        {
            var gw = N("btnW") is > 24 and < 80 ? N("btnW") : BarLayout.SideHit;
            var gh = N("btnH") is > 24 and < 80 ? N("btnH") : BarLayout.SideHit;
            // 描き始めだけ2px高い回がある。その差で歯車を上下させない
            if (Math.Abs(gw - _gearButton.Width) > 2 || Math.Abs(gh - _gearButton.Height) > 2)
                SizeGear(gw, gh);
        }
        if (Parse(J("iconColor")) is { } ic && _gearIcon is not null)
            _gearIcon.SetBrush(Theme.Frozen(ic));
        if (_gearIcon is not null && N("iconSize") is > 12 and < 34)
        {
            // getBBox は線の太さを含まない。実機の画素では上の
            // アイコンが18〜20px、歯車が16〜18pxで、大きさも
            // 太さも少し足りていなかった（2026-12-22 作者）。
            // 線の分を足した実寸へ合わせ、太さはページの
            // stroke-width（塗りのアイコンでは0.07など当てに
            // ならない）でなく画素で見た1.9を使う
            _app.Edit(s => s.RailIconSize = N("iconSize"), save: false);
            var k = (N("iconSize") + 1.8) / 21.7;
            _gearIcon.LayoutTransform = new System.Windows.Media.ScaleTransform(k, k);
            _gearIcon.SetStrokeThickness(1.9);
        }
        // 線が当たっているかは絵の前提なので、姿が変わった回だけ残す。
        // 前は railX=0 のログが残っていたのに誰も見ていなかった
        var railSig = $"rail x={railX:0.#} w={N("railW"):0.#} how={J("railHow")} list x={N("listX"):0.#} how={J("listHow")} win={ActualWidth:0} "
            + $"color={J("railColor")} icons={N("icons"):0} iconCx={N("iconCx"):0.#} "
            + $"iconSize={N("iconSize"):0.#} stroke={N("iconStroke"):0.##} "
            + $"btn={N("btnW"):0}x{N("btnH"):0} iconColor={J("iconColor")}";
        if (railSig != _railSig && reason != "resize")
        {
            _railSig = railSig; Log.Write(railSig);
            if (J("diag").Length > 0) Log.Write("rail diag: " + J("diag")[..Math.Min(1800, J("diag").Length)]);
            if (J("iconDiag").Length > 0) Log.Write("rail icons: " + J("iconDiag"));
        }
        SetRailX(_voiceStrip.ListLine?.X ?? _voiceStrip.RailLine?.X ?? 0); _voiceStrip.InvalidateVisual(); SaveRailCache();
        RevealGear();
        if (railX > 0 && !_railFixedLogged)
        {
            _railFixedLogged = true;
            Log.Write($"startup timing: rail fixed ms={Environment.TickCount64 - _ctorT0} "
                    + $"skipped={_railSkipped} missed={_railMissed}");
        }
    }

    void ApplyPageColor(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text,
            @"rgba?\((\d+)\D+(\d+)\D+(\d+)(?:\D+([\d.]+))?\)");
        if (!m.Success) return;   // 読めない回は今の色（最初は炭色）のまま
        if (m.Groups[4].Success && double.TryParse(m.Groups[4].Value,
                System.Globalization.CultureInfo.InvariantCulture, out var a) && a < 0.9)
            return;
        var color = Color.FromRgb(byte.Parse(m.Groups[1].Value),
            byte.Parse(m.Groups[2].Value), byte.Parse(m.Groups[3].Value));
        if (color == _titleColor && _pageColorApplied) return;
        ApplyPageColor(color, "page");
    }

    void ApplyPageColor(Color color, string from)
    {
        _titleColor = color;
        var hex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        if (S.PageColorHex != hex) _app.Edit(s => s.PageColorHex = hex);
        _frame.SetTitleColor(color);
        _pcOffMark.SetBrush(_frame.TitleDim);
        // 下部バーも同じ色（2026-12-22 作者）。窓全体が1色の面で、
        // 光るのはオーブだけになる。ボタンは暗い球のままなので
        // 明るい背景でもアイコンごと読める
        if (_bar is not null) _bar.Background = Theme.Frozen(color);
        // WebView2 が新しい面積を描くまでの下地。ここが炭色の
        // ままだと、速いリサイズで境目に炭色の帯が出る。通話の
        // 面も同じページなので同じ色でいい
        var drawing = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        _web.DefaultBackgroundColor = drawing;
        if (_callWeb is not null) _callWeb.DefaultBackgroundColor = drawing;
        _leftPane.Background = Theme.Frozen(color);
        _callPane.Background = Theme.Frozen(color);
        _voiceStrip.LightBackground = IsLight(color);
        ApplyBarColors();   // テーマが変わればバーの色もそのテーマの分へ
        RefreshBar();
        _voiceStrip.InvalidateVisual();
        // 濃さは muse.ai 実物の画素計測に合わせる。暗い側は
        // 背景 #181819 の上で #28292B になる濃さ（白の約7.5%）
        _railHoverColor = _voiceStrip.LightBackground
            ? Color.FromArgb(24, 0, 0, 0)
            : Color.FromArgb(19, 255, 255, 255);
        _pageColorApplied = true;
        Log.Write($"title color #{color.R:X2}{color.G:X2}{color.B:X2} (from {from})");
    }
    Color? _titleColor;
    // 色を読めたことと、バーやタイトル帯へ適用したことは別に持つ。
    // 読めた色を先に _titleColor へ入れる経路があると、「同じ色だから
    // 適用済み」という誤判定で適用が一度も走らない（上の注記）
    bool _pageColorApplied;
    string _railSig = "";

    public void ShowInFront()
    {
        _ourShow = true;
        try { Show(); WindowState = WindowState.Normal; Activate(); }
        finally { _ourShow = false; }
    }

    /// <summary>窓が出ていて前面にあるか。「今見ている」の判定はこれだけ。</summary>
    public bool InFront => IsVisible && IsActive && WindowState != WindowState.Minimized;
    bool HiddenNow => !IsVisible || WindowState == WindowState.Minimized;
    bool IWindowPort.Hidden => HiddenNow;
    // こちらが窓を出している最中。タスクバーからの復帰と見分ける
    bool _ourShow;

    /// <summary>
    /// チャットを見るつもりの呼び出し（トレイのアイコンと「開く」、
    /// ホットキー、設定）。隠れている間に左が通話用へ移っていた回は、
    /// 覆いの下で元々開いていたページへ戻し始めてから出す。
    /// </summary>
    public void SummonWindow(string source) => _app.Summon(source);

    Color? PersistedPageColor()
    {
        try
        {
            return ColorConverter.ConvertFromString(S.PageColorHex) is Color c ? c : null;
        }
        catch { return null; }
    }

    public void HideToTray() { SaveGeometry(); Hide(); }
    void SaveGeometry()
    {
        if (WindowState != WindowState.Normal) return;
        // 窓は通話で動かさないので、今の姿がそのまま本人の大きさだ。
        // 狭い窓でチャットボタンを押して広げた回も、本人の操作として残る
        _app.Edit(s =>
        {
            s.WindowLeft = Left; s.WindowTop = Top;
            s.WindowWidth = Width; s.WindowHeight = Height;
        });
    }
    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveGeometry();
        if (S.CloseToTray) { e.Cancel = true; Hide(); }
    }

    public void OpenSettings()
    {
        var w = new SettingsWindow(_app, () => _voiceStrip.LightBackground,
            () => { ApplyBarColors(); RefreshBar(); });
        w.Owner = this;
        w.ShowDialog();
        _app.NoteSettingsClosed();
    }
}
