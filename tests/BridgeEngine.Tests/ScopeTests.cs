using WakeMuse.BridgeEngine;

/// <summary>
/// 「触ってよい範囲」のテスト。押さえるのは、制限なしで今までどおり
/// 通ること、オンで範囲外が全部断られること、パスの回り込み、
/// 非常用が生きていること。管理者モードはエンジンがそもそも知らない
/// 概念で、判定に権限の旗が入る口が無いことが「管理者でも効く」の実体。
/// </summary>
static class ScopeTests
{
    static AccessPolicy Policy(
        string[]? folders = null, string[]? apps = null, string[]? shell = null,
        string[]? disabled = null) => new()
    {
        Enabled = true,
        Folders = folders ?? new[] { @"C:\work" },
        Apps = apps ?? new[] { "chrome" },
        ShellCommands = shell ?? Array.Empty<string>(),
        DisabledVerbCategories = new HashSet<string>(disabled ?? Array.Empty<string>()),
        ProtectedPaths = new[] { @"C:\work\wake-muse" },
    };

    static bool Ok(AccessPolicy p, params AccessDemand[] d) =>
        AccessScope.Check(p, new AccessSubject(d), "shell").Allowed;

    static AccessDemand.Path Path(string v) => new("ファイルの保存先", v);

    public static async Task OffMeansUnchanged()
    {
        // 申告が無くても、範囲外でも、オフなら中身が走る
        var ran = 0;
        var engine = new BridgeEngine(new EngineOptions { AccessPolicy = () => AccessPolicy.Off });
        var a = await engine.SubmitAsync(new ExecutionRequest { Kind = "shell" },
            _ => { ran++; return Task.FromResult(WorkOutcome.Ok()); });
        var b = await engine.SubmitAsync(new ExecutionRequest
        {
            Kind = "file",
            DescribeAccess = () => throw new Exception("オフのときは申告も組み立てない"),
        }, _ => { ran++; return Task.FromResult(WorkOutcome.Ok()); });
        Check.Equal(ExecutionStatus.Completed, a.Status, "申告なしでも通る");
        Check.Equal(ExecutionStatus.Completed, b.Status, "申告の組み立てもしない");
        Check.Equal(2, ran, "両方とも実行された");
        // 設定に項目が無い既存の人は、ポリシー未指定でも同じ
        var plain = new BridgeEngine();
        var c = await plain.SubmitAsync(new ExecutionRequest { Kind = "shell" },
            _ => Task.FromResult(WorkOutcome.Ok()));
        Check.Equal(ExecutionStatus.Completed, c.Status, "ポリシー未指定も制限なし");
    }

    public static async Task OnBlocksBeforeWork()
    {
        var ran = 0;
        var engine = new BridgeEngine(new EngineOptions { AccessPolicy = () => Policy() });
        var outside = await engine.SubmitAsync(new ExecutionRequest
        {
            Kind = "file", DescribeAccess = () => new AccessSubject(Path(@"C:\secret\a.txt")),
        }, _ => { ran++; return Task.FromResult(WorkOutcome.Ok()); });
        var undeclared = await engine.SubmitAsync(new ExecutionRequest { Kind = "new-route" },
            _ => { ran++; return Task.FromResult(WorkOutcome.Ok()); });
        var inside = await engine.SubmitAsync(new ExecutionRequest
        {
            Kind = "file", DescribeAccess = () => new AccessSubject(Path(@"C:\work\a.txt")),
        }, _ => { ran++; return Task.FromResult(WorkOutcome.Ok()); });

        Check.Equal(ExecutionStatus.Blocked, outside.Status, "範囲外は blocked");
        Check.Equal(ExecutionStatus.Blocked, undeclared.Status, "申告の無い新しい経路も断る");
        Check.Equal(ExecutionStatus.Completed, inside.Status, "範囲内は通る");
        Check.Equal(1, ran, "走ったのは範囲内の1件だけ");
        // Muse が利用者に聞き直せる材料が全部入っている
        Check.Contains("scope_denied", outside.Stderr, "機械が読む印");
        Check.Contains(@"C:\secret\a.txt", outside.Stderr, "断った相手");
        Check.Contains(@"C:\work", outside.Stderr, "許可されているフォルダ");
        Check.Contains("chrome", outside.Stderr, "許可されているアプリ");
        Check.Contains("利用者に聞いてください", outside.Stderr, "次の手");
        Check.Contains("回り込まないでください", outside.Stderr, "迂回の禁止");
    }

    public static Task PathBypasses()
    {
        var p = Policy();
        Check.True(Ok(p, Path(@"C:\work\sub\a.txt")), "配下は通る");
        Check.True(Ok(p, Path(@"c:\WORK\SUB\A.TXT")), "大文字小文字は区別しない");
        Check.True(Ok(p, Path("C:/work/sub/a.txt")), "区切りの向きは問わない");
        Check.True(Ok(p, Path(@"\\?\C:\work\a.txt")), "長パス表記も同じ場所");
        Check.True(!Ok(p, Path(@"C:\work\..\secret\a.txt")), ".. で外へ出られない");
        Check.True(!Ok(p, Path(@"C:\work\sub\..\..\secret")), "深い .. も同じ");
        Check.True(!Ok(p, Path(@"C:\workspace\a.txt")), "名前の頭が同じだけでは配下ではない");
        Check.True(!Ok(p, Path(@"D:\work\a.txt")), "別のドライブ");
        Check.True(!Ok(p, Path(@"\\server\share\work\a.txt")), "共有も別の場所");
        Check.True(!Ok(p, Path("relative\\a.txt")), "相対パスは受けない");
        Check.True(!Ok(p, Path("")), "空のパス");
        Check.True(!Ok(p, Path(@"C:\work\wake-muse\settings.json")),
            "範囲に入っていても自分の設定は触れない");
        Check.True(!Ok(p, Path(@"C:\work\wake-muse. \settings.json")),
            "末尾のドットと空白で別名に見せかけられない");

        // シンボリックリンクで許可フォルダの中から外を指す道
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "wake-scope-" + Guid.NewGuid().ToString("N")[..8]);
        var inside = System.IO.Path.Combine(root, "inside");
        var outsideDir = System.IO.Path.Combine(root, "outside");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outsideDir);
        try
        {
            try { Directory.CreateSymbolicLink(System.IO.Path.Combine(inside, "link"), outsideDir); }
            catch { return Task.CompletedTask; }   // 権限の無い Windows では作れない
            var scoped = Policy(folders: new[] { inside }) with { ProtectedPaths = Array.Empty<string>() };
            Check.True(Ok(scoped, Path(System.IO.Path.Combine(inside, "a.txt"))), "実在の配下は通る");
            Check.True(!Ok(scoped, Path(System.IO.Path.Combine(inside, "link", "a.txt"))),
                "リンクの先が外なら断る");
            Check.True(!Ok(scoped, Path(System.IO.Path.Combine(inside, "link", "new", "a.txt"))),
                "リンクの先のまだ無い場所も断る");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
        return Task.CompletedTask;
    }

    public static Task ShellIsHonest()
    {
        AccessDemand.Shell Sh(string command, string? cwd = @"C:\work\repo") =>
            new("シェル", command, cwd);

        // 既定はシェルそのものが止まる。フォルダを許可していても同じ
        var noShell = Policy();
        Check.True(!Ok(noShell, Sh("git status")), "頭が空ならシェルは全部断る");
        Check.Contains("シェルは止まっています",
            AccessScope.Check(noShell, new AccessSubject(Sh("git status")), "shell").Denial!,
            "理由が返る");

        var p = Policy(shell: new[] { "git status", "git log", "dotnet build", "Get-ChildItem" });
        Check.True(Ok(p, Sh("git status")), "許可した頭");
        Check.True(Ok(p, Sh("git status --short")), "引数は自由");
        Check.True(Ok(p, Sh("GIT.EXE log --oneline -5")), "名前と大文字小文字");
        Check.True(Ok(p, Sh("dotnet build src/App -c Release")), "複数語の頭");
        Check.True(Ok(p, Sh("git log --grep='a; b | c'")), "単引用符の中は文字どおり");
        Check.True(!Ok(p, Sh("git push")), "同じプログラムでも許可していない頭は断る");
        Check.True(!Ok(p, Sh("git")), "頭より短い");
        Check.True(!Ok(p, Sh("git status; Remove-Item C:\\secret")), "連結");
        Check.True(!Ok(p, Sh("git status && whoami")), "&& の連結");
        Check.True(!Ok(p, Sh("git status | Out-File x")), "パイプ");
        Check.True(!Ok(p, Sh("git status > out.txt")), "リダイレクト");
        Check.True(!Ok(p, Sh("git status $(whoami)")), "部分式");
        Check.True(!Ok(p, Sh("git status $env:USERPROFILE")), "変数展開");
        Check.True(!Ok(p, Sh("git status\nwhoami")), "改行");
        Check.True(!Ok(p, Sh("git status `; whoami")), "バッククォート");
        Check.True(!Ok(p, Sh("powershell -NoProfile -EncodedCommand aGVsbG8=")),
            "エンコード済みスクリプト");
        Check.True(!Ok(Policy(shell: new[] { "powershell" }),
            Sh("powershell -EncodedCommand aGVsbG8=")), "powershell を許可していても中身の見えない形は断る");
        Check.True(!Ok(p, Sh("git status", cwd: @"C:\secret")), "作業場所が外");
        Check.True(!Ok(p, Sh("git status", cwd: null)), "作業場所の明示が無い");
        Check.True(!Ok(p, Sh(@"git -C C:\secret status")), "引数の絶対パスで外へ出られない");
        Check.True(!Ok(p, Sh(@"dotnet build --output=C:\secret\out")), "= の右のパスも見る");
        Check.True(!Ok(p, Sh("Get-ChildItem ..\\..\\secret")), ".. の引数も作業場所から畳む");
        Check.True(Ok(p, Sh("Get-ChildItem ..\\other")), "許可フォルダの中へ戻る .. は通る");
        Check.True(Ok(p, Sh("git log https://example.com/a")), "URL はパスとして見ない");
        // パスで書いた頭は場所まで一致を求める
        var byPath = Policy(shell: new[] { @"C:\tools\git.exe status" });
        Check.True(Ok(byPath, Sh(@"C:\tools\git.exe status")), "場所まで同じ");
        Check.True(!Ok(byPath, Sh(@"C:\evil\git.exe status")), "同名の別物は断る");
        return Task.CompletedTask;
    }

    public static Task AppsAndVerbs()
    {
        var p = Policy(apps: new[] { "chrome", "YouTube", @"C:\tools\editor.exe" });
        AccessDemand.App App(AppIdentity id) => new("入力", id);
        Check.True(Ok(p, App(new AppIdentity(Process: "chrome", Title: "何か"))), "プロセス名");
        Check.True(Ok(p, App(new AppIdentity(Process: "msedge", Title: "動画 - YouTube"))),
            "題名で書けばブラウザを問わない");
        Check.True(Ok(p, App(new AppIdentity(ExecutablePath: @"C:\tools\editor.exe"))), "実行ファイル");
        Check.True(!Ok(p, App(new AppIdentity(ExecutablePath: @"C:\evil\editor.exe"))),
            "パスで書いたら場所まで見る");
        Check.True(!Ok(p, App(new AppIdentity(Process: "notepad", Title: "メモ"))), "書いてないアプリ");
        Check.True(!Ok(p, App(new AppIdentity())), "素性の分からない相手");

        // 動詞はカテゴリ。切った分だけ止まる
        var quiet = Policy(disabled: new[] { VerbCategories.Status });
        Check.True(Ok(quiet, new AccessDemand.Verb("volume.set", VerbCategories.Volume)), "音量は日常のまま");
        Check.True(Ok(quiet, new AccessDemand.Verb("weather", VerbCategories.Weather)), "天気も同じ");
        Check.True(!Ok(quiet, new AccessDemand.Verb("status", VerbCategories.Status)),
            "状態と一覧は切れる");
        // どれか1件でも範囲外なら、ルーチン全体を走らせない
        Check.True(!Ok(p,
            new AccessDemand.Verb("volume.set", VerbCategories.Volume),
            new AccessDemand.App("アプリを開く", new AppIdentity(Process: "notepad"))),
            "混ざっていたら全部止める");
        Check.True(!Ok(p, new AccessDemand.Unscoped("UI要素の取得（mode=all）", "全走査")),
            "言い表せないものは断る");
        Check.True(Ok(p, new AccessDemand.Nothing("撮影（写り込むウィンドウなし）")),
            "壁紙だけの撮影は通る");
        return Task.CompletedTask;
    }

    public static Task ScriptsAreApps()
    {
        AccessDemand.App App(AppIdentity id) => new("アプリを開く", id);
        AccessDemand.Shell Sh(string command, string? cwd = @"C:\work\repo") =>
            new("シェル", command, cwd);

        var p = Policy(
            apps: new[] { @"C:\tools\do.py", @"C:\tools\run.ps1" },
            shell: new[] { "python", "powershell" });

        // 直接開く相手がスクリプト自身なら、パスで当たる
        Check.True(Ok(p, App(new AppIdentity(ExecutablePath: @"C:\tools\do.py"))),
            "登録したスクリプト自身");
        Check.True(Ok(p, App(new AppIdentity(ExecutablePath: @"c:\TOOLS\DO.PY"))),
            "大文字小文字は区別しない");
        // インタプリタ経由でも、題名・表示名にスクリプトが出ていれば当たる
        Check.True(Ok(p, App(new AppIdentity(Process: "python",
            ExecutablePath: @"C:\Python312\python.exe", Title: @"C:\tools\do.py"))),
            "題名にスクリプトのパスが出ている");
        Check.True(Ok(p, App(new AppIdentity(Process: "python",
            ExecutablePath: @"C:\Python312\python.exe", Label: "do.py を実行"))),
            "表示名にスクリプト名が出ている");
        // スクリプトの出ていないインタプリタは当たらない。
        // 当たると登録以外のスクリプトまで通る「丸ごと許可」になる
        Check.True(!Ok(p, App(new AppIdentity(Process: "python",
            ExecutablePath: @"C:\Python312\python.exe"))), "インタプリタだけでは当たらない");
        Check.True(!Ok(p, App(new AppIdentity(ExecutablePath: @"C:\tools\other.py"))),
            "登録していないスクリプト");

        // 素のファイル名で書いても、直接開く相手と題名・表示名で当たる
        var byName = Policy(apps: new[] { "do.py" });
        Check.True(Ok(byName, App(new AppIdentity(ExecutablePath: @"D:\anywhere\do.py"))),
            "ファイル名で書いて直接開く");
        Check.True(!Ok(byName, App(new AppIdentity(Process: "python",
            ExecutablePath: @"C:\Python312\python.exe"))),
            "ファイル名でもインタプリタは当たらない");

        // フォルダの許可でも当たる（許可フォルダの中に置いたスクリプト）
        var folderOnly = Policy(apps: Array.Empty<string>());
        Check.True(Ok(folderOnly, App(new AppIdentity(ExecutablePath: @"C:\work\scripts\job.py"))),
            "許可フォルダの中のスクリプト");
        Check.True(!Ok(folderOnly, App(new AppIdentity(ExecutablePath: @"C:\work\tool.exe"))),
            "フォルダの中でも .exe は起動の許可にはならない");
        Check.True(!Ok(folderOnly, App(new AppIdentity(ExecutablePath: @"C:\elsewhere\job.py"))),
            "フォルダの外のスクリプトは登録が要る");

        // シェルの引数: 登録したスクリプトは、フォルダの外でも通る
        Check.True(Ok(p, Sh("python C:\\tools\\do.py")), "python + 登録スクリプト");
        Check.True(Ok(p, Sh("powershell -File C:\\tools\\run.ps1")), "powershell -File + 登録スクリプト");
        // 同じインタプリタでも、登録していないスクリプトは止まる
        Check.True(!Ok(p, Sh("python C:\\tools\\other.py")), "未登録のスクリプトは止まる");
        // インタプリタを実行ファイルとして登録しても、スクリプトの
        // 引数が素通しにはならない（丸ごと許可にしない）
        var exeRegistered = Policy(
            apps: new[] { @"C:\Python312\python.exe" }, shell: new[] { "python" });
        Check.True(!Ok(exeRegistered, Sh("python C:\\tools\\do.py")),
            "インタプリタの登録はスクリプトを素通ししない");
        // 空白を含むパスは、引用符でくくれば1つの引数として当たる
        var spaced = Policy(apps: new[] { @"C:\my tools\do.py" }, shell: new[] { "python" });
        Check.True(Ok(spaced, Sh("python \"C:\\my tools\\do.py\"")),
            "空白を含むパス（引用符つき）");
        Check.True(!Ok(spaced, Sh("python \"C:\\my tools\\other.py\"")),
            "空白を含むパスでも未登録は止まる");
        return Task.CompletedTask;
    }

    public static async Task EmergencyStaysOutside()
    {
        // 非常用はスケジューラを通らない。範囲を全部閉じても、
        // 状態・ログ・緊急停止・再起動はそのまま使える
        var closed = Policy(folders: Array.Empty<string>(), apps: Array.Empty<string>());
        var engine = new BridgeEngine(new EngineOptions { AccessPolicy = () => closed });
        var blocked = await engine.SubmitAsync(new ExecutionRequest
        {
            Id = "x", Kind = "shell",
            DescribeAccess = () => new AccessSubject(new AccessDemand.Shell("シェル", "whoami", @"C:\work")),
        }, _ => Task.FromResult(WorkOutcome.Ok()));
        Check.Equal(ExecutionStatus.Blocked, blocked.Status, "本道は閉じている");
        Check.True(engine.GetStatus() is not null, "状態確認は返る");
        Check.Contains("scope_denied", engine.GetLogTail("x") ?? "", "ログにも理由が残る");
        var stop = await engine.EmergencyStopAsync();
        Check.True(stop.Folded, "緊急停止は通る");
        var restarted = false;
        var report = await engine.RestartAsync(() => { restarted = true; return Task.CompletedTask; });
        Check.True(report.RestartInvoked && restarted, "再起動も通る");
    }

    public static async Task SubjectReadAtExecution()
    {
        // 待機中に窓の並びが変わっても、実行の直前の相手で判定する
        var policy = Policy();
        var engine = new BridgeEngine(new EngineOptions { AccessPolicy = () => policy });
        var gate = new Gate();
        var first = engine.Submit(new ExecutionRequest
        {
            Id = "first", Kind = "input",
            DescribeAccess = () => new AccessSubject(new AccessDemand.Nothing("待ちだけ")),
        }, async _ => { await gate.Wait; return WorkOutcome.Ok(); });
        var target = "chrome";
        var second = engine.Submit(new ExecutionRequest
        {
            Id = "second", Kind = "input",
            DescribeAccess = () => new AccessSubject(
                new AccessDemand.App("クリック", new AppIdentity(Process: target))),
        }, _ => Task.FromResult(WorkOutcome.Ok()));
        target = "notepad";   // 待っている間に相手が入れ替わった
        gate.Open();
        await first.Completion;
        Check.Equal(ExecutionStatus.Blocked, (await second.Completion).Status,
            "投入時ではなく実行直前の相手で断る");

        // 設定の変更もその場で効く（再起動なしで絞れる・戻せる）
        policy = AccessPolicy.Off;
        var third = await engine.SubmitAsync(new ExecutionRequest { Kind = "shell" },
            _ => Task.FromResult(WorkOutcome.Ok()));
        Check.Equal(ExecutionStatus.Completed, third.Status, "オフへ戻せば制限なしに戻る");
    }
}
