using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using WakeMuse.Core;
using WakeMuse.Features;
using WakeMuse.Services;
using ComboBox = System.Windows.Controls.ComboBox;

namespace WakeMuse.Views;

/// <summary>
/// 設定。左に項目の一覧、右に中身のページ分け（2026-12-22 作者）。
/// ページは起動と接続／音声入力／PC操作／見た目で、最初に
/// 開くのは起動と接続。保存は全部その場で効く（「保存して閉じる」は無い。
/// ×で閉じても何も捨てられない）。デザインはメインウィンドウと
/// 統一し、背景はページの色へ追従して全面1色、境目は線1本。
/// 説明や注記は置かない。項目名と状態だけ。
/// </summary>
public sealed partial class SettingsWindow : Window
{
    readonly AppHub _app;
    AppSettings S => _app.Settings;   // 読むだけ。変えるのは _app の操作

    /// <param name="currentLight">今のページが明るいか。見た目どうしの受け渡し。</param>
    /// <param name="barColorsChanged">バーの色を変えたので塗り直してほしい。同上。</param>
    public SettingsWindow(AppHub app, Func<bool>? currentLight = null,
        Action? barColorsChanged = null)
    {
        _app = app;
        Title = "設定";
        Icon = AppIcon.Window();
        Width = 760;
        Height = Math.Min(660, Math.Max(520, SystemParameters.WorkArea.Height - 40));
        MinWidth = 660; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SourceInitialized += (_, _) => PlaceOnOwner();
        Theme.Dark(this);
        var frame = new AuraFrame(this, "設定");
        // 背景はページの色へ追従して全面1色にする。読めていない回は
        // 前回読めた色（PageColorHex）で、それも無ければ素の炭色
        Color? pageColor = null;
        if (BarColorCatalog.TryNormalizeHex(S.PageColorHex, out var pcHex))
            pageColor = Theme.C(pcHex);
        if (pageColor is { } pc0) frame.SetTitleColor(pc0);
        // 色の1組化の移行。今のテーマで効いている分を正として残す
        _app.MigrateBarColors(currentLight?.Invoke() ?? false);

        void SaveNow() => _app.SaveSettings();
        // 連続で変わる物（スライダー、入力欄）用の遅延保存。最後の
        // 変更から少し置いて1回だけ書く
        System.Windows.Threading.DispatcherTimer Debounce(Action action)
        {
            var t = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(350) };
            t.Tick += (_, _) => { t.Stop(); action(); };
            return t;
        }
        void RelayTouched() => _app.ApplyRelaySettings();

        var pages = new Dictionary<string, UIElement>();
        var navButtons = new Dictionary<string, Border>();
        var contentHost = new Grid();
        if (pageColor is { } pc1)
            contentHost.Background = Theme.Frozen(pc1);

        void ShowPage(string name)
        {
            foreach (var (key, page) in pages)
                page.Visibility = key == name ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (key, btn) in navButtons)
            {
                var sel = key == name;
                btn.Background = sel ? Theme.Surface2 : Brushes.Transparent;
                btn.BorderBrush = sel
                    ? Theme.Frozen(Theme.WithAlpha(Theme.CLine, 190)) : Brushes.Transparent;
            }
        }

        Border NavItem(string name, string icon)
        {
            var g = new Grid { Height = 44 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var ic = new AuraIcon(icon, 21) { VerticalAlignment = VerticalAlignment.Center };
            ic.SetBrush(Theme.Dim);
            ic.Margin = new Thickness(12, 0, 0, 0);
            g.Children.Add(ic);
            var text = Theme.Label(name, 13.5);
            text.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(text, 1); g.Children.Add(text);
            var b = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent,
                Child = g,
                Cursor = System.Windows.Input.Cursors.Hand,
                Margin = new Thickness(0, 0, 0, 4),
            };
            b.MouseLeftButtonUp += (_, _) => ShowPage(name);
            return b;
        }

        ScrollViewer PageHost(UIElement content)
        {
            var inner = new StackPanel { Margin = new Thickness(26, 18, 26, 26) };
            inner.Children.Add(content);
            var sv = new ScrollViewer
            {
                Content = inner,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            // ホイールは自分で拾って動かす。合成入力のホイールでは
            // 既定の経路が動かなかった（2026-12-22 監査）
            sv.PreviewMouseWheel += (_, e) =>
            {
                sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta);
                e.Handled = true;
            };
            return sv;
        }

        // ══ 接続（中継まわりの部品。ページへの組み立ては下の統合の場所）══
        var url = Theme.Box(S.BridgeUrl);
        var email = Theme.Box(S.BridgeEmail);
        var password = Theme.Password();
        if (_app.ReadBridgePassword() is { Length: > 0 } savedPassword) password.Password = savedPassword;
        var urlSave = Debounce(RelayTouched);
        url.TextChanged += (_, _) =>
        {
            _app.Edit(s => s.BridgeUrl = url.Text.Trim(), save: false);
            urlSave.Start();
        };
        email.TextChanged += (_, _) =>
        {
            _app.Edit(s => s.BridgeEmail = email.Text.Trim(), save: false);
            urlSave.Start();
        };
        var pwSave = Debounce(() =>
        {
            _app.SetBridgePassword(password.Password);
            RelayTouched();
        });
        password.PasswordChanged += (_, _) => pwSave.Start();
        var manageRelay = Theme.Check("中継をアプリと一緒に起動・終了する", S.ManageRelayWithApp);
        manageRelay.Click += (_, _) => { _app.Edit(s => s.ManageRelayWithApp = manageRelay.IsChecked == true, save: false); RelayTouched(); };
        var manageFunnel = Theme.Check("Funnelの公開もアプリに合わせる", S.ManageFunnelWithApp);
        manageFunnel.Click += (_, _) => { _app.Edit(s => s.ManageFunnelWithApp = manageFunnel.IsChecked == true, save: false); RelayTouched(); };
        var pbExe = Theme.Box(S.PocketBaseExePath);
        pbExe.MinWidth = 0;
        var pbSave = Debounce(RelayTouched);
        pbExe.TextChanged += (_, _) => { _app.Edit(s => s.PocketBaseExePath = pbExe.Text.Trim(), save: false); pbSave.Start(); };
        var pbPick = Theme.Button("選ぶ", radius: 10);
        pbPick.Height = 36;
        pbPick.Margin = new Thickness(8, 0, 0, 0);
        pbPick.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog
            { Filter = "PocketBase (pocketbase.exe)|pocketbase.exe|実行ファイル (*.exe)|*.exe" };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            pbExe.Text = dlg.FileName;
            _app.Edit(s => s.PocketBaseExePath = dlg.FileName, save: false);
            RelayTouched();
        };
        var pbLine = new Grid();
        pbLine.ColumnDefinitions.Add(new ColumnDefinition());
        pbLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pbLine.Children.Add(pbExe);
        Grid.SetColumn(pbPick, 1); pbLine.Children.Add(pbPick);
        var relayRows = new List<UIElement>();
        var opened = _app.State;
        if (opened.BridgeStatus.Length > 0)
            relayRows.Add(Theme.Label(opened.BridgeStatus, 12, muted: true));
        relayRows.Add(Row("URL", url));
        relayRows.Add(Row("メール", email));
        relayRows.Add(Row("パスワード", password));
        var relayState = opened.RelayStatus.Length > 0 ? opened.RelayStatus
            : S.FunnelUrl.Length > 0 ? $"公開先 {S.FunnelUrl}" : "";
        if (relayState.Length > 0)
            relayRows.Add(Theme.Label(relayState, 12, muted: true));
        relayRows.Add(manageRelay);
        relayRows.Add(manageFunnel);
        relayRows.Add(Row("PocketBaseの場所", pbLine));
        // ページへの組み立ては「起動と接続」の統合の場所で行う

        // ══ 通話 ══
        var chatState = Theme.Label("", 13, muted: true);
        chatState.TextWrapping = TextWrapping.NoWrap;
        chatState.TextTrimming = TextTrimming.CharacterEllipsis;
        void RefreshChatState()
        {
            chatState.Text = CallChatText.Describe(S.CallChatId, S.CallChatTitle);
            chatState.ToolTip = S.CallChatId.Trim().Length > 0
                ? CallChatText.Describe(S.CallChatId, S.CallChatTitle) + "\n" + S.CallChatId.Trim()
                : null;
        }
        RefreshChatState();
        var setChat = Theme.Button("このチャットを通話用にする", radius: 10);
        setChat.Height = 38;
        setChat.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        setChat.Click += async (_, _) =>
        {
            if (!await _app.UseCurrentChatForCallsAsync())
            { chatState.Text = "通話用チャット: 今の画面から取れません"; chatState.ToolTip = null; return; }
            RefreshChatState();
        };
        async Task BackfillChatTitleAsync()
        {
            if (await _app.BackfillCallChatTitleAsync()) RefreshChatState();
        }
        _ = BackfillChatTitleAsync();
        var reply = Theme.Slider(50, 400, S.CallReplyVolumePercent);
        var replySave = Debounce(SaveNow);
        reply.ValueChanged += (_, _) => { _app.Edit(s => s.CallReplyVolumePercent = (int)reply.Value, save: false); replySave.Start(); };
        var micGain = Theme.Slider(50, 600, S.CallMicGainPercent);
        var micGainSave = Debounce(SaveNow);
        micGain.ValueChanged += (_, _) => { _app.Edit(s => s.CallMicGainPercent = (int)micGain.Value, save: false); micGainSave.Start(); };
        var hideAfter = Theme.Check("通話が終わったら隠れる", S.HideAfterCall);
        hideAfter.Click += (_, _) => { _app.Edit(s => s.HideAfterCall = hideAfter.IsChecked == true); };
        var useCall = Theme.Check("合言葉の後に続く言葉をそのまま聞く", S.VoiceCommandUseCall);
        useCall.Click += (_, _) => { _app.Edit(s => s.VoiceCommandUseCall = useCall.IsChecked == true); };
        var chatBlock = new StackPanel();
        chatBlock.Children.Add(chatState);
        setChat.Margin = new Thickness(0, 12, 0, 0);
        chatBlock.Children.Add(setChat);
        // ページへの組み立ては「音声入力」の統合の場所で行う。
        // 「合言葉の後に続く言葉をそのまま聞く」は合言葉の続きの扱いなので
        // 聞き取りの節へ移し、ここには入れない
        var callRows = new UIElement[]
        {
            chatBlock,
            SliderRow("返事の音量", reply, v => $"{(int)v}%"),
            SliderRow("マイクの音量", micGain, v => $"{(int)v}%"),
            hideAfter,
        };

        // ══ 合言葉 ══
        var wakeSwitch = new Theme.Switch { IsOn = S.WakeEnabled };
        wakeSwitch.Changed += on => _app.SetWakeEnabled(on);
        var mic = Theme.Combo();
        mic.Items.Add(new ComboBoxItem { Content = "自動", Tag = "" });
        mic.SelectedIndex = 0;
        var micConfiguredId = S.MicDeviceId;
        var micListed = false;
        mic.SelectionChanged += (_, _) =>
        {
            if (!micListed || mic.SelectedItem is not ComboBoxItem picked) return;
            _app.SetMicrophone((string)picked.Tag);
            micConfiguredId = S.MicDeviceId;
        };
        async Task LoadMicsAsync()
        {
            var devices = await _app.ListMicrophonesAsync();
            if (devices is null) return;
            foreach (var (name, id) in devices)
                mic.Items.Add(new ComboBoxItem { Content = name, Tag = id });
            micListed = true;
            mic.SelectedItem = mic.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Tag == micConfiguredId) ?? mic.Items[0];
        }
        _ = LoadMicsAsync();
        // 拾いやすさ。保存値は WakeConfidence（小さいほど拾いやすい）で、
        // スライダーは逆向きにして右ほど拾いやすくする
        var sens = Theme.Slider(0.2, 0.9, 1.1 - S.WakeConfidence);
        var sensSave = Debounce(() => { SaveNow(); _app.WakeSettingsChanged(); });
        sens.ValueChanged += (_, _) =>
        {
            _app.Edit(s => s.WakeConfidence = Math.Clamp(1.1 - sens.Value, 0.2, 0.9), save: false);
            sensSave.Start();
        };
        var sensRow = new StackPanel();
        sensRow.Children.Add(SliderRow("拾いやすさ", sens,
            v => $"{(int)((v - 0.2) / 0.7 * 100)}%"));
        var sensEnds = new Grid();
        sensEnds.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        sensEnds.ColumnDefinitions.Add(new ColumnDefinition());
        sensEnds.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        var sensLeft = Theme.Label("拾いにくい", 11, muted: true);
        Grid.SetColumn(sensLeft, 1); sensEnds.Children.Add(sensLeft);
        var sensRight = Theme.Label("拾いやすい", 11, muted: true);
        sensRight.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
        Grid.SetColumn(sensRight, 2); sensEnds.Children.Add(sensRight);
        sensEnds.Margin = new Thickness(0, 2, 0, 0);
        sensRow.Children.Add(sensEnds);
        var wait = Theme.Slider(500, 3000, S.VoiceCommandContinuationWaitMs);
        var waitSave = Debounce(SaveNow);
        wait.ValueChanged += (_, _) =>
        {
            _app.Edit(s => s.VoiceCommandContinuationWaitMs = (int)wait.Value, save: false);
            waitSave.Start();
        };
        var chime = Theme.Check("感知時に通知音を鳴らす", S.VoiceChimeEnabled);
        chime.Click += (_, _) => { _app.Edit(s => s.VoiceChimeEnabled = chime.IsChecked == true); };
        // ══ 音声入力（通話＋合言葉の統合ページ）══
        // 旧「通話」と旧「合言葉」を合体した（2026-12-22 作者）。
        // 上の節「聞き取り」: 合言葉の聞き取りと、合言葉に続く
        // 声の命令の扱い。下の節「通話」: 通話用チャットと通話の
        // 音量・終わり方。声が耳へ入る側から話す側へ、という
        // 使う順に並ぶため、この順にした。
        // マイクの選択は1つだけここに置く。設定の MicDeviceId は
        // 合言葉の聞き取りと通話の両方が使う共有の物で（通話側は
        // ResolveMicTargetAsync が合言葉側と同じマイクを対象に
        // する）、2か所に置くと食い違うため。
        // マイクの音量（CallMicGainPercent）は通話へ流す音声の
        // ゲイン専用で、合言葉の聞き取りには効かない（聞き取り側は
        // InputGain 1.0 と自動ゲイン）ので、通話の節に置く
        var voiceRows = new List<UIElement>
        {
            Theme.Label("聞き取り", 11.5, muted: true),
            SwitchRow("合言葉", "sparkle", wakeSwitch),
            Row("マイク", mic),
            sensRow,
            SliderRow("続きを待つ時間", wait, v => $"{v / 1000:0.0}s"),
            useCall,
            chime,
            Theme.Label("通話", 11.5, muted: true),
        };
        voiceRows.AddRange(callRows);
        pages["音声入力"] = PageHost(Rows(voiceRows.ToArray()));

        // ══ PC操作 ══
        // 独立した PC操作スイッチは無い（2026-12-22 セッションへ統合）。
        // このページに残るのはセッションの状態と、管理者モードと範囲。
        // 権限は「管理者モードの有無」だけ（同日 作者）。土台
        // （読み書き・シェル・入力・撮影・命令）は固定で、レベルを
        // 選ぶカードはやめた。保存値は従来どおり PermissionLevelValue
        // （オフ=2／オン=3）で持つので移行は要らない。開始・停止の
        // ボタンはこのスイッチの下に寄せてある
        var adminSwitch = new Theme.Switch { IsOn = S.Level == PermissionLevel.Admin };
        var adminButton = Theme.Button("", radius: 10);
        adminButton.Height = 38;
        adminButton.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        void RefreshAdmin()
        {
            var s = _app.State;
            adminButton.Content = s.AdminMode ? "管理者モードを止める" : "管理者モードを始める";
            adminButton.IsEnabled = adminSwitch.IsOn && s.SessionOpen;
            adminButton.Opacity = adminButton.IsEnabled ? 1 : 0.45;
        }
        adminButton.Click += (_, _) => _app.ToggleAdminMode();
        adminSwitch.Changed += on =>
        {
            _app.Edit(s => s.PermissionLevelValue = on ? 3 : 2);
            RefreshAdmin();
        };
        RefreshAdmin();
        // セッション（2026-12-22 PC操作と統合）。制御はこのトグル
        // 1つで、開くと PC操作も有効になり中継も動く。状態はブリッジが
        // 持ち、メインウィンドウのトグルとここで同じ物を見る（二重管理
        // にはしない。切り替えは AppHub の SetSessionAsync を通す）。
        // オンにする時だけ確認ダイアログを出す
        var sessionState = Theme.Label("", 12, muted: true);
        Theme.Switch? sessionSwitchRef = null;
        var sessionPending = false;
        void RefreshSession()
        {
            var open = _app.State.SessionOpen;
            sessionState.Text = open ? "開いています" : "閉じています";
            if (!sessionPending && sessionSwitchRef is not null && sessionSwitchRef.IsOn != open)
                sessionSwitchRef.IsOn = open;
            RefreshAdmin();
        }
        var sessionSwitch = new Theme.Switch { IsOn = opened.SessionOpen };
        sessionSwitchRef = sessionSwitch;
        sessionSwitch.Changed += async on =>
        {
            sessionPending = true;
            try
            {
                if (on)
                {
                    if (!SessionConfirm.Show(this)) sessionSwitch.IsOn = false;
                    else await _app.SetSessionAsync(true);
                }
                else await _app.SetSessionAsync(false);
            }
            finally
            {
                sessionPending = false;
                RefreshSession();
            }
        };
        void OnAppChanged(AppPart part) { if (part == AppPart.All) RefreshSession(); }
        _app.Changed += OnAppChanged;
        Closed += (_, _) => _app.Changed -= OnAppChanged;
        RefreshSession();
        var pcPage = new StackPanel();
        pcPage.Children.Add(Rows(
            SwitchRow("セッション", "shield", sessionSwitch, sessionState),
            SwitchRow("管理者モード", "shield", adminSwitch),
            adminButton));
        pcPage.Children.Add(ScopeSection());
        pages["PC操作"] = PageHost(pcPage);

        // ══ 見た目 ══
        var colorRows = new StackPanel();
        void SetBarColor(string key, string hex)
        {
            _app.Edit(s => s.BarColors[key] = hex);
            barColorsChanged?.Invoke();
        }
        void BuildColorRows()
        {
            colorRows.Children.Clear();
            var resolved = BarColorCatalog.Resolve(S);
            foreach (var entry in BarColorCatalog.Entries)
            {
                var captured = entry;
                var swatch = new Border
                {
                    Width = 38, Height = 30, CornerRadius = new CornerRadius(8),
                    Background = Theme.Frozen(Theme.C(resolved[captured.Key])),
                    BorderBrush = Theme.Frozen(Theme.WithAlpha(Theme.CLine, 190)),
                    BorderThickness = new Thickness(1),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var hexBox = Theme.Box(resolved[captured.Key]);
                hexBox.MinWidth = 0; hexBox.Width = 104;
                var error = Theme.Label("使えません", 11, muted: true);
                error.Foreground = Theme.RedLine;
                error.Visibility = Visibility.Collapsed;
                error.Margin = new Thickness(8, 0, 0, 0);
                void CommitHex()
                {
                    if (BarColorCatalog.TryNormalizeHex(hexBox.Text, out var norm))
                    {
                        error.Visibility = Visibility.Collapsed;
                        hexBox.BorderBrush = Theme.Border;
                        hexBox.Text = norm;
                        swatch.Background = Theme.Frozen(Theme.C(norm));
                        SetBarColor(captured.Key, norm);
                    }
                    else
                    {
                        // 黙って元へ戻さない。弾いたことが画面で分かる形に
                        // して、入力はそのまま残す
                        error.Visibility = Visibility.Visible;
                        hexBox.BorderBrush = Theme.RedLine;
                    }
                }
                hexBox.LostFocus += (_, _) => CommitHex();
                hexBox.KeyDown += (_, e) =>
                { if (e.Key == Key.Enter) CommitHex(); };
                swatch.MouseLeftButtonUp += (_, _) =>
                {
                    var c = Theme.C(BarColorCatalog.Resolve(S)[captured.Key]);
                    using var dlg = new ColorDialog
                    {
                        Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B),
                        FullOpen = true,
                    };
                    if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                    var norm = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
                    error.Visibility = Visibility.Collapsed;
                    hexBox.BorderBrush = Theme.Border;
                    hexBox.Text = norm;
                    swatch.Background = Theme.Frozen(Theme.C(norm));
                    SetBarColor(captured.Key, norm);
                };
                var pair = new Grid();
                pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
                pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pair.Children.Add(swatch);
                Grid.SetColumn(hexBox, 2); pair.Children.Add(hexBox);
                Grid.SetColumn(error, 3); pair.Children.Add(error);
                colorRows.Children.Add(Row(captured.Label, pair));
            }
        }
        BuildColorRows();
        var resetColors = Theme.Button("既定に戻す", radius: 10);
        resetColors.Height = 38;
        resetColors.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        resetColors.Margin = new Thickness(0, 12, 0, 0);
        resetColors.Click += (_, _) =>
        {
            _app.Edit(s => s.BarColors.Clear());
            barColorsChanged?.Invoke();
            BuildColorRows();
        };
        var colorBlock = new StackPanel();
        colorBlock.Children.Add(colorRows);
        colorBlock.Children.Add(resetColors);
        pages["見た目"] = PageHost(colorBlock);

        // ══ 起動（旧「窓と起動」の中身）══
        var closeTray = Theme.Check("×でトレイにしまう", S.CloseToTray);
        closeTray.Click += (_, _) => { _app.Edit(s => s.CloseToTray = closeTray.IsChecked == true); };
        var minTray = Theme.Check("最小化でもトレイにしまう", S.MinimizeToTray);
        minTray.Click += (_, _) => { _app.Edit(s => s.MinimizeToTray = minTray.IsChecked == true); };
        var startup = Theme.Check("Windows起動時に常駐する", S.StartWithWindows);
        startup.Click += (_, _) => _app.SetStartWithWindows(startup.IsChecked == true);
        // ホットキーはキーを押して決める。自由入力は無効な文字列が
        // 黙って保存されて効かなくなるので置かない
        var hotkeyButton = Theme.Button(S.Hotkey, radius: 10);
        hotkeyButton.Height = 38;
        hotkeyButton.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        var capturing = false;
        void EndCapture(string text, bool rejected = false)
        {
            capturing = false;
            hotkeyButton.Content = text;
            hotkeyButton.BorderBrush = rejected ? Theme.RedLine : Theme.Border;
        }
        hotkeyButton.Click += (_, _) =>
        {
            capturing = true;
            hotkeyButton.Content = "キーを押してください";
            hotkeyButton.BorderBrush = Theme.Accent;
            hotkeyButton.Focus();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (!capturing) return;
            e.Handled = true;
            if (e.Key == Key.Escape) { EndCapture(S.Hotkey); return; }
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
            var mods = new List<string>();
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods.Add("Ctrl");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods.Add("Alt");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods.Add("Shift");
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods.Add("Win");
            string keyName;
            if (key >= Key.A && key <= Key.Z) keyName = key.ToString();
            else if (key >= Key.D0 && key <= Key.D9) keyName = ((int)key - (int)Key.D0).ToString();
            else if (key >= Key.F1 && key <= Key.F24) keyName = key.ToString();
            else { EndCapture(S.Hotkey, rejected: true); return; }
            var text = string.Join("+", mods.Append(keyName));
            if (!HotkeyText.IsValid(text)) { EndCapture(S.Hotkey, rejected: true); return; }
            _app.SetHotkey(text);
            EndCapture(text);
        };
        // ══ 起動と接続（統合ページ）══
        // 旧「窓と起動」を「接続」へ合体した（2026-12-22 作者）。
        // 起動の節を上に置く。ページ名が「起動と接続」で、常駐と
        // トレイとホットキーはアプリが立ち上がった直後の姿の話、
        // 中継はその先で要る接続の話、という使う順に並ぶため。
        // 節の見出しは PC操作ページの「権限」と同じ小さい muted で、
        // Rows の区切り線が見出しの上に来て節の境目になる
        var mergedRows = new List<UIElement>
        {
            Theme.Label("起動", 11.5, muted: true),
            startup, closeTray, minTray,
            Row("ホットキー", hotkeyButton),
            Theme.Label("接続", 11.5, muted: true),
        };
        mergedRows.AddRange(relayRows);
        pages["起動と接続"] = PageHost(Rows(mergedRows.ToArray()));

        // ══ 骨格 ══
        var nav = new StackPanel { Margin = new Thickness(14, 18, 14, 14) };
        foreach (var (name, icon) in new[]
                 {
                     ("起動と接続", "monitor"), ("音声入力", "phone"),
                     ("PC操作", "shield"), ("見た目", "expand"),
                 })
        {
            var item = NavItem(name, icon);
            navButtons[name] = item;
            nav.Children.Add(item);
            contentHost.Children.Add(pages[name]);
        }
        var shell = new Grid();
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        shell.ColumnDefinitions.Add(new ColumnDefinition());
        shell.Children.Add(nav);
        var divider = new Border { Background = Theme.Frozen(Theme.WithAlpha(Theme.CLine, 160)) };
        Grid.SetColumn(divider, 1); shell.Children.Add(divider);
        Grid.SetColumn(contentHost, 2); shell.Children.Add(contentHost);
        frame.ContentHost.Children.Add(shell);
        ShowPage("起動と接続");
    }

    void PlaceOnOwner()
    {
        try
        {
            if (Owner is not { IsVisible: true } owner) return;
            var handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
            if (handle == IntPtr.Zero) return;
            var area = Screen.FromHandle(handle).WorkingArea;
            var fromDevice = PresentationSource.FromVisual(this)
                ?.CompositionTarget?.TransformFromDevice;
            if (fromDevice is not { } m) return;
            var topLeft = m.Transform(new Point(area.Left, area.Top));
            var bottomRight = m.Transform(new Point(area.Right, area.Bottom));
            var bounds = owner.WindowState == WindowState.Normal
                ? new WindowPlacement.Rect(owner.Left, owner.Top, owner.Width, owner.Height)
                : new WindowPlacement.Rect(topLeft.X, topLeft.Y,
                    bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
            Height = Math.Max(MinHeight, Math.Min(Height, bottomRight.Y - topLeft.Y - 16));
            var (left, top) = WindowPlacement.CenterOnOwner(bounds, Width, Height,
                new WindowPlacement.Rect(topLeft.X, topLeft.Y,
                    bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y));
            Left = left;
            Top = top;
        }
        catch (Exception ex)
        {
            Log.Write("settings placement: " + ex.Message);
        }
    }

    /// <summary>区切り線1本でつないだ行の集まり。カードの面は置かない。</summary>
    static StackPanel Rows(params UIElement[] rows)
    {
        var stack = new StackPanel();
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0)
                stack.Children.Add(new Border
                {
                    Height = 1,
                    Background = Theme.Frozen(Theme.WithAlpha(Theme.CLine, 130)),
                });
            stack.Children.Add(new Border
            {
                Padding = new Thickness(0, 11, 0, 11),
                Child = rows[i],
            });
        }
        return stack;
    }

    static Grid SwitchRow(string label, string icon, Theme.Switch sw, TextBlock? note = null)
    {
        var g = new Grid { MinHeight = 36 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var ic = new AuraIcon(icon, 22) { VerticalAlignment = VerticalAlignment.Center };
        ic.SetBrush(Theme.Dim);
        g.Children.Add(ic);
        var text = Theme.Label(label, 13.5);
        text.Margin = new Thickness(14, 0, 0, 0);
        Grid.SetColumn(text, 1); g.Children.Add(text);
        if (note is not null) { Grid.SetColumn(note, 2); g.Children.Add(note); }
        Grid.SetColumn(sw, 3); g.Children.Add(sw);
        return g;
    }

    static Grid Row(string label, UIElement control)
    {
        var g = new Grid { MinHeight = 36 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(Theme.Label(label));
        if (control is FrameworkElement f) f.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    static Grid SliderRow(string label, Slider slider, Func<double, string> format)
    {
        var g = Row(label, slider);
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        var value = new TextBlock
        {
            Text = format(slider.Value), FontSize = 11.5, Foreground = Theme.Dim,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
        };
        slider.ValueChanged += (_, e) => value.Text = format(e.NewValue);
        Grid.SetColumn(value, 2);
        g.Children.Add(value);
        return g;
    }

    static Grid CheckPair(UIElement a, UIElement? b)
    {
        var g = new Grid { MinHeight = 36 };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var e in new[] { a, b })
            if (e is FrameworkElement f) f.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(a);
        if (b is not null) { Grid.SetColumn(b, 1); g.Children.Add(b); }
        return g;
    }
}
