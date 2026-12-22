using WakeMuse.VoiceVerbs;

// 開いた窓の特定と、命令で始まった通話を閉じる条件。どちらも実機で
// 間違えると本人の作業を壊す分なので、場面を並べて固定しておく。
// 特定の方は「前面が元の窓のまま Chrome の窓だけ増えた」が
// 2026-12-20 の実機のずれそのもので、閉じる方は「会話の途中で切れない」
// が一番大事な線になる。

static class WindowTests
{
    static WindowSnapshotEntry W(long hwnd, string title, string? process, int pid = 100,
        bool minimized = false, int width = 1200, int height = 800, string? cls = null) =>
        new(hwnd, title, process, pid, cls, minimized, new WindowRect(0, 0, width, height), "DISPLAY1");

    static Dictionary<long, WindowSnapshotEntry> Before(params WindowSnapshotEntry[] ws) =>
        ws.ToDictionary(w => w.Hwnd);

    public static Task Identification()
    {
        var streamlabs = W(1, "Streamlabs Desktop", "Streamlabs OBS", 46064);
        var oldChrome = W(2, "ライブ配信 - YouTube Studio", "chrome", 17508);
        var before = Before(streamlabs, oldChrome);

        // 実機のずれ。窓は増えたが前面は元の窓のまま
        var fresh = W(3, "無題 - Google Chrome", "chrome", 17508);
        var got = WindowIdentification.Find(before, new[] { streamlabs, fresh, oldChrome },
            1, 1, new[] { "chrome" }, ownPid: 999);
        Check.That(got is { How: "new_window", Rank: 0 } && got.Window.Hwnd == 3,
            "前面が変わらなくても増えた窓を特定する: " + got);

        // タブとして開いた回は窓が増えず、題名だけが変わる
        var tabbed = oldChrome with { Title = "YouTube" };
        got = WindowIdentification.Find(before, new[] { streamlabs, tabbed },
            1, 1, new[] { "chrome" }, 999);
        Check.That(got is { How: "title_changed", Rank: 1 } && got.Window.Hwnd == 2,
            "タブは題名の変化で当てる: " + got);

        // 単一インスタンスが既存窓で受けて、前面へ来た回
        got = WindowIdentification.Find(before, new[] { oldChrome, streamlabs },
            1, 2, new[] { "chrome" }, 999);
        Check.That(got is { How: "existing_raised", Rank: 1 }, "既存窓が前に来た回: " + got);

        // 何も変わっていなければ、最後の受け皿を許すまで特定しない
        Check.That(WindowIdentification.Find(before, new[] { streamlabs, oldChrome },
            1, 1, new[] { "chrome" }, 999) is null, "変化が無いのに特定している");
        got = WindowIdentification.Find(before, new[] { streamlabs, oldChrome },
            1, 1, new[] { "chrome" }, 999, allowExisting: true);
        Check.That(got is { How: "existing_match", Rank: 3 } && !got.EvidenceOfOpen,
            "既存窓は証拠なしとして分ける: " + got);

        // 起動画面が本命より前に居ても、本命らしい方を取る
        var splash = W(4, "", "Premiere", 200, width: 400, height: 200);
        var main = W(5, "プロジェクト", "Premiere", 200);
        got = WindowIdentification.Find(before, new[] { splash, main, streamlabs },
            1, 1, new[] { "Premiere" }, 999);
        Check.That(got!.Window.Hwnd == 5, "起動画面を掴んでいる");
        Check.That(!splash.LooksLikeMainWindow, "起動画面を本命らしいと言っている");

        // 相手が分からない起動（既定ブラウザ）でも、増えた窓で当てる。
        // シェルの補助窓とドラッグの絵と自分の窓は相手にしない
        var toast = W(6, "通知", "ShellExperienceHost", 300);
        var drag = W(7, "Drag", "explorer", 301, cls: "SysDragImage");
        var own = W(8, "wake-muse", "wake-muse", 999);
        got = WindowIdentification.Find(before, new[] { toast, drag, own, fresh, streamlabs },
            1, 1, Array.Empty<string>(), 999);
        Check.That(got!.Window.Hwnd == 3, "補助窓を掴んでいる: " + got);

        // 別のプロセスの窓しか増えなかった回は、弱い候補として分ける
        var other = W(9, "別アプリ", "Steam", 400);
        got = WindowIdentification.Find(before, new[] { other, streamlabs },
            1, 1, new[] { "game" }, 999);
        Check.That(got is { How: "new_other_process", Rank: 2 }, "別プロセス: " + got);

        // 既に開いている相手は、前面に居る窓、無ければ Z順で最初の窓
        var minimized = W(10, "最小化", "chrome", 17508, minimized: true);
        Check.That(WindowIdentification.ExistingMatch(
            new[] { streamlabs, minimized, oldChrome }, new[] { "chrome" }, 999)!.Hwnd == 2,
            "最小化している窓を先に取っている");
        Check.That(WindowIdentification.ExistingMatch(
            new[] { streamlabs, oldChrome, fresh }, new[] { "chrome" }, 999, foregroundNow: 3)!.Hwnd == 3,
            "前面の窓を取っていない");
        return Task.CompletedTask;
    }
}
