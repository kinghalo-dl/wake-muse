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
/// 下部は A2「オーブ中心」（2026-12-20 作者）の並びの帯で、
/// WebView は帯の上まで。ページには CSS 等で一切手を入れない
/// （2026-12-24 作者。入力欄を持ち上げる方式は見切れが出て廃止）。
/// 中央にオーブと通話、右端に通話中だけ出る小さなパネルのアイコン。
/// 位置は窓幅だけで決まるので（BarLayout）、要素の出し入れでも
/// 通話の開始と終了でも中央は跳ねない。帯の地はページの背景色に
/// 合わせ、ページの縦の区切り線は帯の中へ続きを描く。
/// オーブ自体がミュートボタンになる。ボタンに文字は使わない。
/// 再読み込みとセッションのトグルと歯車はタイトル帯の右側へ
/// 寄せた（ミュートはオーブだけ）。合言葉とPC操作と管理者モードは設定の「操作」へ、緊急停止は
/// トレイの右クリックが本籍（ジョブの間だけボタン列にも出る）。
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
    // 下部の並びは窓幅だけで決まる（BarLayout）。帯の地はページの
    // 背景色に合わせる（ApplyPageColor）
    Grid? _bar;
    Border? _stripHost;
    readonly List<ResizeGrip> _resizeGrips = new();
    AuraButton? _orbButton, _panelButton;
    // タイトル帯の右側へ寄せた操作の絵（2026-12-24 作者）。
    // 歯車と再読み込み。セッションはスイッチそのものを持つ
    AuraIcon? _headGearIcon;
    Theme.Switch? _sessionSwitch;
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
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(73) });

        // 左はチャットの列で、通話でも触らない。普段はこの列が全幅、
        // 通話中は残りの幅を受ける。ボタン列は列の中にも入れない。
        // 通話のたびに列が縮んで中央が窓の真ん中から外れるためだ
        // （2026-12-20 作者の指摘）。帯は窓の幅いっぱいの2行目に置く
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
        var deck = BuildBar();
        ApplyRailCache();
        _stripHost = new Border { Child = deck };
        Grid.SetRow(_stripHost, 1);
        Grid.SetColumnSpan(_stripHost, 2);
        root.Children.Add(_stripHost);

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

    UIElement BuildBar()
    {
        // オーブがミュート。硝子の箱は無い。
        // 仕切り線も無く、声の面だけだ。並びは BarLayout が窓幅だけで
        // 決める。中央にオーブと通話、右端にパネル。歯車とトグルは
        // タイトル帯へ移した（BuildHeaderControls）。この deck が
        // 窓の2行目の帯に入る
        var deck = new Grid { Height = 73 };
        _bar = deck;
        deck.Children.Add(_voiceStrip);
        deck.SizeChanged += (_, _) => LayoutBar();

        BuildHeaderControls();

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
    /// タイトル帯の右側の操作（2026-12-24 作者。下部バーの廃止で
    /// 設定とトグルをヘッドへ寄せた）。左から再読み込み、セッション
    /// のトグル、歯車（設定）。ラベルは付けない。再読み込みは左の
    /// ページだけが対象で、エラー画面で止まった回を手で戻すための
    /// 物（自動では繰り返さない）。ミュートは下のオーブだけにあり、
    /// ヘッドには置かない（2026-12-24 作者「いらん」）。
    /// セッションはオンの時だけ確認ダイアログを出し、オフは即効
    /// （バーの歯車脇にあった頃と同じ決め）。
    /// </summary>
    void BuildHeaderControls()
    {
        var reloadIcon = new AuraIcon("reload", 17)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        reloadIcon.SetBrush(Theme.Dim);
        var reload = new AuraButton(34, 15, reloadIcon, ownDisc: false);
        reload.MouseLeftButtonUp += (_, _) => _app.ReloadChatPage();
        _frame.Controls.Children.Add(reload);

        var sessionSwitch = new Theme.Switch
        {
            IsOn = _app.State.SessionOpen,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        _sessionSwitch = sessionSwitch;
        sessionSwitch.Changed += on =>
        {
            if (on)
            {
                if (!SessionConfirm.Show(this)) sessionSwitch.IsOn = false;
                else _ = _app.SetSessionAsync(true);
            }
            else _ = _app.SetSessionAsync(false);
        };
        _frame.Controls.Children.Add(sessionSwitch);

        var gearIcon = new AuraIcon("gear", 17)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        gearIcon.SetBrush(Theme.Dim);
        _headGearIcon = gearIcon;
        var gear = new AuraButton(34, 15, gearIcon, ownDisc: false);
        gear.MouseLeftButtonUp += (_, _) => OpenSettings();
        _frame.Controls.Children.Add(gear);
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
        if (_sessionSwitch is not null && _sessionSwitch.IsOn != s.SessionOpen)
            _sessionSwitch.IsOn = s.SessionOpen;
        _pcOffMark.Visibility = s.PcOn ? Visibility.Collapsed : Visibility.Visible;
        _stopButton.Visibility = s.JobActive ? Visibility.Visible : Visibility.Collapsed;
        _frame.Status.Text = s.StatusLine;
        RefreshDictation();   // ミュートと通話で押せない顔に変わる
        LayoutBar();   // パネルの出入りと塗り。位置自体は幅でしか変わらない
        UpdateAura();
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
            // ページの姿の変化は、ページ側の見張り（LookWatchJs）が
            // 変わった瞬間に知らせる。周期で見張ると、周期に当たった
            // 回だけ綺麗に追従し、外れた回は遅れて違和感が出た
            // （2026-12-24 作者）。タイマーは見張りが死んだ回への
            // 保険として5秒に1回だけ残す
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(LookWatchJs); }
            catch (Exception ex) { Log.Write("look watch register: " + ex.Message); }
            core.WebMessageReceived += OnLookWatchMessage;
            var titleTimer = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromSeconds(5) };
            titleTimer.Tick += (_, _) => { _ = SyncPageLookAsync(scan: false, "tick"); };
            titleTimer.Start();
            _app.OpenFirstPage();
        }
        catch (Exception ex)
        {
            Log.Write("webview2 unavailable: " + ex.Message);
            _app.NoteWebViewMissing();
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
        // 前回読めた線の位置だけを、起動直後の中央寄せへ最初から置く。
        // ページの描画を待ってから置き直すと、ボタン列が1回描かれて
        // からもう一度描き直される（2026-12-22 作者）。線の色と幅は
        // バーへ続きを描いていた頃の名残で、今は描画に使わないが、
        // 保存の形は変えずに残す
        if (S.RailX <= 0) return;
        Color Pc(string v) => ColorConverter.ConvertFromString(v) is not Color c ? Colors.Transparent
            : c == Colors.White || c == Colors.Black ? Color.FromArgb(31, c.R, c.G, c.B) : c;
        try
        {
            _voiceStrip.RailLine = (S.RailX, Math.Max(1, S.RailW), Pc(S.RailColor));
            if (S.ListX > 0) _voiceStrip.ListLine = (S.ListX, Math.Max(1, S.ListW), Pc(S.ListColor));
            _railXShown = _railXTarget = S.ListX > 0 ? S.ListX : S.RailX;
            LayoutBar();
        }
        catch { /* 壊れた控えは捨てて、最初の読みで決め直す */ }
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
        // 追従感のため間隔は一律250ms。描けた直後も開閉の直後も、
        // 間を置くと帯の線と色が遅れて見える（2026-12-24 作者）
        _railRetryTimer.Interval = TimeSpan.FromMilliseconds(250);
        _railRetryTimer.Stop(); _railRetryTimer.Start();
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
            || S.RailColor != Cs(r.Value.Color) || (l is not null && S.ListColor != Cs(l.Value.Color));
        if (!dirty) return;
        _app.Edit(s =>
        {
            s.RailX = r.Value.X; s.RailW = r.Value.Width; s.RailColor = Cs(r.Value.Color);
            s.ListX = l?.X ?? 0; s.ListW = l?.Width ?? 0; s.ListColor = l is null ? "" : Cs(l.Value.Color);
        });
    }

    // 2秒ごとに読む分。色と、列や一覧の出入りが分かる要約だけ
    // ページ側の見張り。文書の生成時に先入れされ、DOMの変化を
    // MutationObserver で受けて、姿の要約（PageLookJs と同じ作り）が
    // 変わったときだけ postMessage で知らせる。変化の途中でも
    // 100ms ごとに要約を取り直すので、開閉のアニメーションの
    // 途中経過も届き、帯が動きに連動する。変化が無ければ
    // 何も送らないし、アプリ側の周期読みも走らない
    const string LookWatchJs = """
        (() => {
          if (window.__wakeLookWatch) return;
          window.__wakeLookWatch = true;
          const opaque = c => c && !/rgba\(\s*0\s*,\s*0\s*,\s*0\s*,\s*0\s*\)|transparent/.test(c);
          const sig = () => {
            let bg = '';
            for (const el of [document.body, document.documentElement]) {
              if (!el) continue;
              const c = getComputedStyle(el).backgroundColor;
              if (opaque(c)) { bg = c; break; }
            }
            const box = el => { const r = el.getBoundingClientRect();
              return el.tagName + Math.round(r.left) + '+' + Math.round(r.width); };
            const parts = [innerWidth, bg];
            for (const el of [...document.querySelectorAll('nav,aside')].slice(0, 12)) parts.push(box(el));
            const edge = document.elementFromPoint(4, innerHeight * 0.6);
            if (edge) parts.push(box(edge));
            return bg + '\n' + parts.join('|');
          };
          let last = '', timer = 0;
          const check = () => {
            timer = 0;
            let s = '';
            try { s = sig(); } catch { return; }
            if (s === last) return;
            last = s;
            try { window.chrome.webview.postMessage('wake-look:' + s); } catch { }
          };
          const kick = () => { if (!timer) timer = setTimeout(check, 100); };
          const start = () => {
            if (!document.body || window.__wakeLookWatchOn) return;
            window.__wakeLookWatchOn = true;
            new MutationObserver(kick).observe(document.body,
              { childList: true, subtree: true, attributes: true,
                attributeFilter: ['class', 'style'] });
            check();
          };
          if (document.body) start();
          else document.addEventListener('DOMContentLoaded', start, { once: true });
        })()
        """;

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
          // 一覧の地の色。帯の左側をこの色で塗って、パネルが帯まで
          // 続いて見えるようにするため（2026-12-24 作者）。線の
          // すぐ左の点に居る要素から祖先をたどり、最初の不透明な
          // 背景を取る。線の決め方（border / nav）に依らない
          const bgAt = (x, y) => {
            for (const el of document.elementsFromPoint(x, y)) {
              for (let e = el; e && e !== document.documentElement; e = e.parentElement) {
                const c = getComputedStyle(e).backgroundColor;
                if (opaque(c)) return c;
              }
            }
            return '';
          };
          let panelColor = '';
          if (list) panelColor = bgAt(Math.max(0, list.x - 10), innerHeight / 2);
          // 列（レール）の地の色。本文の地とは別色で、帯の左端は
          // こちらに合わせないと帯だけ黒く浮く（2026-12-24 実機）
          const railBg = col.length ? bgAt(iconCx, innerHeight * 0.6) : '';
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
            railHow: rail ? rail.how : '', listX: list ? list.x : 0, listW: list ? list.w : 0, listColor: list ? list.bc : '', listHow: list ? list.how : '', panelColor, railBg, icons: col.length, diag,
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
    /// ページ側の見張りからの知らせ。姿の要約が変わったときだけ
    /// 届く。要約の作りは PageLookJs と同じで、門番（RailGate）が
    /// そのまま使える。色はその場で当て、線の探索は門番が要ると
    /// 言った回だけ走らせる。
    /// </summary>
    void OnLookWatchMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var m = e.TryGetWebMessageAsString();
            if (m is null || !m.StartsWith("wake-look:", StringComparison.Ordinal)) return;
            var body = m["wake-look:".Length..];
            var nl = body.IndexOf('\n');
            if (nl < 0) return;
            if (!_webReady || HiddenNow || !_shown.ChatSettled) return;
            ApplyPageColor(body[..nl]);
            if (_railGate.ShouldScan(body[(nl + 1)..]))
                _ = SyncPageLookAsync(scan: true, "watch");
        }
        catch { /* 知らせの形が崩れた回は、保険の周期で拾う */ }
    }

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
            N("vw"), Environment.TickCount64 - _settledAt, confirmed: reason == "watch");
        if (railX <= 0) _railMissed++;
        // 掴んで変えている間は続けて走るので残さない
        if (reason != "resize")
            Log.Write($"rail scan ({reason}): ms={ms} rail={railX:0.#} list={N("listX"):0.#} {(apply ? "applied" : "held")}");
        // 読めなかっただけの回は今の姿のまま置き、少し後に探し直す
        if (!apply) { RetryRailSoon(); return; }
        // 縦の線の位置と色。帯の中へ続きを描く（VoiceStrip）。
        // 列が無いと決まった回は消す。一覧の地の色は、一覧が
        // 開いている回だけ帯の左側を塗るために持つ
        _voiceStrip.RailLine = railX > 0 && Parse(J("railColor")) is { } rc
            ? (railX, Math.Max(1, N("railW")), rc) : null;
        _voiceStrip.ListLine = N("listX") > 0 && Parse(J("listColor")) is { } lc
            ? (N("listX"), Math.Max(1, N("listW")), lc) : null;
        _voiceStrip.PanelColor = _voiceStrip.ListLine is not null
            && Parse(J("panelColor")) is { } pc ? pc : null;
        _voiceStrip.RailBg = Parse(J("railBg")) is { } rb ? rb : null;
        // 姿が変わった回は、開閉のアニメーションの終わりを取り直す
        // ために1回だけ追いかける。変わらなければ追わない
        var nowState = $"{_voiceStrip.RailLine?.X:0.#}/{_voiceStrip.ListLine?.X:0.#}";
        if (nowState != _railAppliedState)
        {
            _railAppliedState = nowState;
            RetryRailSoon();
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
        // ヘッドの操作の色もタイトル帯に合わせる。明るい背景では
        // 暗い側の線にする（窓ボタンと同じ TitleDim の決め）
        _headGearIcon?.SetBrush(_frame.TitleDim);
        // WebView2 が新しい面積を描くまでの下地。ここが炭色の
        // ままだと、速いリサイズで境目に炭色の帯が出る。通話の
        // 面も同じページなので同じ色でいい。下の帯の地も同じ色で、
        // ページと帯が1枚の面に見えるようにする
        var drawing = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        _web.DefaultBackgroundColor = drawing;
        if (_callWeb is not null) _callWeb.DefaultBackgroundColor = drawing;
        if (_stripHost is not null) _stripHost.Background = Theme.Frozen(color);
        _leftPane.Background = Theme.Frozen(color);
        _callPane.Background = Theme.Frozen(color);
        _voiceStrip.LightBackground = IsLight(color);
        ApplyBarColors();   // テーマが変わればバーの色もそのテーマの分へ
        RefreshBar();
        _voiceStrip.InvalidateVisual();
        _pageColorApplied = true;
        Log.Write($"title color #{color.R:X2}{color.G:X2}{color.B:X2} (from {from})");
    }
    Color? _titleColor;
    // 色を読めたことと、バーやタイトル帯へ適用したことは別に持つ。
    // 読めた色を先に _titleColor へ入れる経路があると、「同じ色だから
    // 適用済み」という誤判定で適用が一度も走らない（上の注記）
    bool _pageColorApplied;
    string _railSig = "";
    string _railAppliedState = "";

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
    double IWindowPort.CallColumnWidth => _rightColumn.ActualWidth;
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
