using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using WakeMuse.Core;
using WakeMuse.Features;
using WakeMuse.Services;
using WakeMuse.Views;
using Application = System.Windows.Application;

namespace WakeMuse;

/// <summary>
/// トレイ常駐の入口。普段は隠れていて、合言葉「ミューズ」かホットキーか
/// トレイのクリックで出てくる。ここは部品の組み立てと、トレイと
/// ホットキーだけを持つ。
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 起動時の自己差し替え（2026-12-22）。pending に新しい
        // ビルドがあれば、起動役へ渡して終わる。差し替えは起動役が
        // 本体の終了を待って行うので、再起動の速さに依存しない。
        // 起動役から起動された回（AppliedArg つき）は手渡ししない
        try
        {
            var dir = AppContext.BaseDirectory;
            if (SelfUpdate.ShouldHandOff(
                    System.IO.File.Exists(System.IO.Path.Combine(dir,
                        SelfUpdate.PendingDirName, SelfUpdate.MarkerFileName)),
                    System.IO.File.Exists(System.IO.Path.Combine(dir, SelfUpdate.BootExeName)),
                    args))
            {
                var bootArgs = args.Concat(new[] { SelfUpdate.HandOffArg })
                    .Select(a => "\"" + a.Replace("\"", "\\\"") + "\"");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = System.IO.Path.Combine(dir, SelfUpdate.BootExeName),
                    Arguments = string.Join(" ", bootArgs),
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                });
                return;
            }
        }
        catch { /* 手渡しに失敗したら今の版でそのまま起動する */ }
        using var mutex = new Mutex(true, "wake-muse-single-instance", out var isNew);
        if (!isNew)
        {
            // 管理者モードへの再起動だけは、前のプロセスが降りるのを待つ。
            if (!(args.Contains("--admin-mode") || args.Contains("--normal-mode") || args.Contains("--admin")))
                return;
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(15))) return;
            }
            catch (AbandonedMutexException)
            {
                // 前が Environment.Exit や強制終了で去ると、ミューテックスは
                // 放棄された状態で渡ってくる。所有権自体は取れているので、
                // ここで落とすと再起動の後継が上がらない（2026-12-19 実機。
                // 非常用 restart でアプリだけ消え、公開が残った）。
            }
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var host = new Host(args.Contains("--tray") || args.Contains("--normal-mode") || args.Contains("--admin-mode"),
            args.Contains("--admin-mode") || args.Contains("--admin"));
        app.Run();
        GC.KeepAlive(host);
    }
}

sealed class Host
{
    readonly SettingsStore _store = new();
    readonly DefinitionsService _defs = new();
    readonly IUiThread _ui = new DispatcherUiThread();
    readonly BridgeService _bridge;
    readonly RelayProcessService _relay;
    readonly AppHub _app;
    readonly MainWindow _window;
    readonly NotifyIcon _tray = new();
    readonly Icon _iconListening = AppIcon.Tray(listening: true, inCall: false);
    readonly Icon _iconMuted = AppIcon.Tray(listening: false, inCall: false);
    readonly Icon _iconCall = AppIcon.Tray(listening: true, inCall: true);
    HwndSource? _hotkeySource;
    const int HotkeyId = 0x574D;

    public Host(bool startHidden, bool adminMode = false)
    {
        _store.Load();
        // セッションは再起動したら閉じた状態から始まる（2026-12-22 統合）。
        // PC操作はセッションに統合されたので、保存されていたオンも
        // ここで落としておく。これをしないと、中継だけが起動直後から
        // 動いて「閉じた状態」と食い違う
        if (_store.Settings.PcOn)
        {
            _store.Settings.PcControlEnabled = false;
            _store.Save(notify: false);
            Log.Write("session closed at startup (pc control off)");
        }
        _defs.LoadLocal();
        _ = _defs.RefreshAsync(_store.Settings.DefinitionsUrl);
        _bridge = new BridgeService(_store, _ui) { StartInAdminMode = adminMode };
        _relay = new RelayProcessService(_store, _ui);
        _app = new AppHub(_store, _defs, _bridge, _relay, _ui);
        _window = new MainWindow(_app);
        _app.Changed += part => { if (part == AppPart.Listening) UpdateTray(); };
        BuildTray();
        _app.Start(() => new WindowInteropHelper(_window).Handle);
        _store.Changed += RegisterHotkey;
        // トレイの「終了」以外（Windowsの終了、管理者モードへの再起動）でも、
        // 自分が起こした中継と自分が公開したFunnelは閉じてから去る。
        Application.Current.Exit += (_, _) => StopRelayBlocking();
        Application.Current.SessionEnding += (_, _) => StopRelayBlocking();
        RegisterHotkey();
        _app.SyncWake();
        Log.Write($"started definitions={_defs.Version} level={(int)_bridge.EffectiveLevel} elevated={BridgeService.Elevated}");
        if (!startHidden || !_store.Settings.FirstRunDone) _window.ShowInFront();
    }

    AppSettings S => _store.Settings;

    /// <summary>
    /// トレイの見た目で聞いてる／ミュート／通話中が分かるようにする。
    /// 文字だけだとホバーするまで分からない。
    /// </summary>
    void UpdateTray()
    {
        var s = _app.State;
        if (s.CallBusy) { _tray.Icon = _iconCall; _tray.Text = "wake-muse（通話中）"; }
        else if (s.Muted) { _tray.Icon = _iconMuted; _tray.Text = "wake-muse（ミュート中）"; }
        else if (!s.WakeEnabled) { _tray.Icon = _iconMuted; _tray.Text = "wake-muse（合言葉オフ）"; }
        else { _tray.Icon = _iconListening; _tray.Text = "wake-muse（聞き取り中）"; }
    }

    void BuildTray()
    {
        _tray.Icon = _iconListening;
        _tray.Visible = true;
        _tray.Text = "wake-muse";
        var menu = new ContextMenuStrip();
        menu.Items.Add("開く", null, (_, _) => _window.SummonWindow("tray"));
        menu.Items.Add("通話", null, (_, _) => { if (!S.Muted) _app.ToggleCall("tray-call"); });
        // 設定へ下げた分も含めて、トレイから全部切り替えられる。
        // 緊急停止の本籍はここで、下部にはジョブが動いている間だけ出る
        // PC操作はセッションに統合された（2026-12-22）。トレイからも
        // 同じトグルを触る。オンの確認ダイアログは窓側が出す
        var pc = new ToolStripMenuItem("セッション");
        pc.Click += (_, _) => _ = _window.ToggleSessionAsync();
        var wakeItem = new ToolStripMenuItem("合言葉");
        wakeItem.Click += (_, _) => _app.SetWakeEnabled(!S.WakeEnabled);
        var mute = new ToolStripMenuItem("ミュート");
        mute.Click += (_, _) => _app.ToggleMute();
        var admin = new ToolStripMenuItem("管理者モード");
        admin.Click += (_, _) => _app.ToggleAdminMode();
        menu.Items.Add(pc); menu.Items.Add(wakeItem); menu.Items.Add(mute); menu.Items.Add(admin);
        menu.Items.Add("緊急停止", null, (_, _) => _app.EmergencyStop());
        menu.Items.Add("設定", null, (_, _) => { _window.SummonWindow("tray"); _window.OpenSettings(); });
        // ボタン探索の定義の版は設定のページから外した（2026-12-22）。
        // 置き場所はここで、押す物ではなく表示だけ
        menu.Items.Add(new ToolStripMenuItem($"定義 {_defs.Version}（{_defs.Source}）") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, async (_, _) =>
        {
            _tray.Visible = false;
            await _app.ShutDownAsync();
            Application.Current.Shutdown();
        });
        menu.Opening += (_, _) =>
        {
            var s = _app.State;
            pc.Checked = s.SessionOpen; wakeItem.Checked = s.WakeEnabled;
            mute.Checked = s.Muted; admin.Checked = s.AdminMode;
            admin.Enabled = S.Level == PermissionLevel.Admin && s.SessionOpen;
        };
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) =>
        { if (e.Button == MouseButtons.Left) _window.SummonWindow("tray"); };
    }

    bool _relayStopped;
    void StopRelayBlocking()
    {
        if (_relayStopped) return;
        _relayStopped = true;
        try { Task.Run(async () => await _relay.StopAsync()).Wait(TimeSpan.FromSeconds(30)); }
        catch (Exception ex) { Log.Write("relay stop on exit: " + ex.Message); }
        _relay.Dispose();
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

    void RegisterHotkey()
    {
        if (_hotkeySource is null)
        {
            _hotkeySource = new HwndSource(new HwndSourceParameters("wake-muse-hotkey")
                { Width = 0, Height = 0, WindowStyle = 0 });
            _hotkeySource.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == 0x0312 && w.ToInt32() == HotkeyId)
                {
                    handled = true;
                    if (_window.IsVisible && !_app.State.CallBusy) _window.HideToTray();
                    else _window.SummonWindow("hotkey");
                }
                return IntPtr.Zero;
            });
        }
        UnregisterHotKey(_hotkeySource.Handle, HotkeyId);
        uint mods = 0x4000; // MOD_NOREPEAT
        uint vk = 0;
        foreach (var part in S.Hotkey.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= 0x0002; break;
                case "alt": mods |= 0x0001; break;
                case "shift": mods |= 0x0004; break;
                case "win": mods |= 0x0008; break;
                default:
                    if (part.Length == 1) vk = char.ToUpperInvariant(part[0]);
                    else if (part.StartsWith('F') && int.TryParse(part[1..], out var f)) vk = (uint)(0x70 + f - 1);
                    break;
            }
        }
        if (vk != 0 && !RegisterHotKey(_hotkeySource.Handle, HotkeyId, mods, vk))
            Log.Write($"hotkey {S.Hotkey} を登録できません（他アプリと競合）");
    }
}
