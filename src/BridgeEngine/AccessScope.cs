using System.Text.RegularExpressions;

namespace WakeMuse.BridgeEngine;

/// <summary>
/// 「触ってよい範囲」（ホワイトリスト）の判定本体。エンジンが実行の直前に
/// ここを1回だけ通す。経路ごとに判定を散らすと、後で足した経路から漏れる
/// ためだ。統合側の仕事は、命令が何に触るかを <see cref="AccessSubject"/>
/// として申告することだけで、通すかどうかの判断は持たない。申告の無い
/// 命令は、範囲がオンの間は断る。新しい経路を足して申告を忘れた場合に
/// 黙って通るのではなく、断られて気づく形にしてある。
///
/// 既定はオフで、オフの間は申告の組み立ても含めて何もしない。今まで
/// 制限なしで使っていた人の使い方は変わらない。入れたい人が入れる
/// つまみで、オンのときだけ「書いてないものは全部断る」になる。
///
/// シェルは正直に扱う。任意のシェルが通るならフォルダの制限は見かけ
/// だけになるので、範囲がオンの間はシェルを既定で止め、許可した
/// コマンドの頭（"git status" のような複数語も可）で始まる1つの
/// コマンドだけを通す。連結・パイプ・リダイレクト・部分式・変数展開は
/// 受けない。ただし許可したプログラム自体ができることは止められない
/// （python を許可すれば python ができることは全部できる）。そこは
/// 利用者が頭を選ぶときの判断で、導入手順書に書いてある。
///
/// 非常用（状態・緊急停止・ログ・再起動）はスケジューラを通らないので、
/// ここにも来ない。制限を入れた人が自分のアプリを止められなくなる形
/// にはならない。管理者モードでも判定は同じで、権限が上がったから
/// 範囲が消えることは無い。
/// </summary>
public sealed record AccessPolicy
{
    public bool Enabled { get; init; }
    /// <summary>ファイルの読み書きとシェルの作業場所としてよいフォルダ（配下を含む）。</summary>
    public IReadOnlyList<string> Folders { get; init; } = Array.Empty<string>();
    /// <summary>入力と撮影の相手、開いてよいアプリ。プロセス名・実行ファイル・題名のどれでも書ける。スクリプトファイル（.py など）も書け、その場合はスクリプト自身のパスで当てる。</summary>
    public IReadOnlyList<string> Apps { get; init; } = Array.Empty<string>();
    /// <summary>許可するシェルコマンドの頭。空ならシェルは全部断る。</summary>
    public IReadOnlyList<string> ShellCommands { get; init; } = Array.Empty<string>();
    /// <summary>動詞のカテゴリごとの可否。日常の操作なので、切った分だけ止まる。</summary>
    public IReadOnlySet<string> DisabledVerbCategories { get; init; } = new HashSet<string>();
    /// <summary>
    /// 範囲に書かれていても触らせない場所。アプリ自身の設定が入る。
    /// 設定ファイルを書き換えて範囲そのものを外す道を塞ぐためだ。
    /// </summary>
    public IReadOnlyList<string> ProtectedPaths { get; init; } = Array.Empty<string>();

    public static readonly AccessPolicy Off = new();
}

/// <summary>動詞のカテゴリ名。設定と申告の両方がこの文字列を使う。</summary>
public static class VerbCategories
{
    public const string Media = "media";       // 再生
    public const string Volume = "volume";     // 音量
    public const string Weather = "weather";   // 天気
    public const string Status = "status";     // 状態と一覧
    public const string Voice = "voice";       // 音声の設定（待ち・感度）

    public static string Label(string category) => category switch
    {
        Media => "再生", Volume => "音量", Weather => "天気",
        Status => "状態と一覧", Voice => "音声の設定", _ => category,
    };
}

/// <summary>アプリやウィンドウ1つの素性。取れた分だけでよい。</summary>
public sealed record AppIdentity(
    string? Process = null, string? ExecutablePath = null,
    string? Title = null, string? Label = null)
{
    public string Describe()
    {
        var name = Title is { Length: > 0 } ? $"「{Title}」"
            : Label is { Length: > 0 } ? $"「{Label}」"
            : Process ?? ExecutablePath ?? "不明なアプリ";
        return Process is { Length: > 0 } p && !name.Contains(p, StringComparison.OrdinalIgnoreCase)
            ? $"{name}（{p}）" : name;
    }
}

/// <summary>命令が触るもの1件。統合側が申告し、エンジンが判定する。</summary>
public abstract record AccessDemand(string What)
{
    /// <summary>ファイルやフォルダへの読み書き。許可フォルダの配下でなければならない。</summary>
    public sealed record Path(string What, string Value) : AccessDemand(What);
    /// <summary>入力・撮影・起動・終了の相手のアプリやウィンドウ。</summary>
    public sealed record App(string What, AppIdentity Identity) : AccessDemand(What);
    /// <summary>シェル1件。コマンド全体と作業場所をそのまま渡す。</summary>
    public sealed record Shell(string What, string Command, string? WorkingDirectory) : AccessDemand(What);
    /// <summary>動詞のカテゴリ1件。</summary>
    public sealed record Verb(string What, string Category) : AccessDemand(What);
    /// <summary>
    /// 範囲では言い表せないもの（全ウィンドウの走査、相手の特定できない入力など）。
    /// 理由をそのまま利用者と Muse へ返す。
    /// </summary>
    public sealed record Unscoped(string What, string Reason) : AccessDemand(What);
    /// <summary>何にも触らないことが分かっている分（壁紙だけの撮影など）。</summary>
    public sealed record Nothing(string What) : AccessDemand(What);
}

/// <summary>命令1件が触るものの申告。空なら「何にも触らない」ではなく申告漏れとして断る。</summary>
public sealed record AccessSubject(IReadOnlyList<AccessDemand> Demands)
{
    public AccessSubject(params AccessDemand[] demands) : this((IReadOnlyList<AccessDemand>)demands) { }
}

public sealed record AccessDecision(bool Allowed, string? Denial)
{
    public static readonly AccessDecision Ok = new(true, null);
}

public static class AccessScope
{
    /// <summary>
    /// 判定の全部。範囲がオフなら無条件で通す（申告が無くても通す）。
    /// オンなら、申告が無い・空・どれか1件でも範囲外なら断り、理由と
    /// 今許可されている範囲をまとめて返す。Muse が利用者に聞き直せる
    /// 材料にするためで、黙って失敗したり別の経路へ回り込ませたりしない。
    /// </summary>
    public static AccessDecision Check(AccessPolicy policy, AccessSubject? subject, string kind)
    {
        if (!policy.Enabled) return AccessDecision.Ok;
        var problems = new List<string>();
        if (subject is null || subject.Demands.Count == 0)
        {
            problems.Add($"この命令（{kind}）は何に触るかの申告が無いため、範囲がオンの間は実行できません");
        }
        else
        {
            foreach (var demand in subject.Demands)
            {
                if (CheckDemand(policy, demand) is { } problem
                    && !problems.Contains(problem))
                    problems.Add(problem);
            }
        }

        if (problems.Count == 0) return AccessDecision.Ok;
        return new AccessDecision(false,
            "scope_denied: 「触ってよい範囲」の外です。\n"
            + string.Join("\n", problems.Select(p => "- " + p))
            + "\n" + DescribePolicy(policy)
            + "\nこの命令は実行していません。範囲を広げるかどうかは利用者に聞いてください。"
            + "設定の「触ってよい範囲」で変えられます。別の経路で回り込まないでください。");
    }

    public static string DescribePolicy(AccessPolicy policy)
    {
        static string List(IReadOnlyList<string> items, string empty) =>
            items.Count == 0 ? empty : string.Join(" / ", items);
        var off = policy.DisabledVerbCategories.Count == 0 ? "なし"
            : string.Join(" / ", policy.DisabledVerbCategories.Select(VerbCategories.Label));
        return "今許可されているのは次の範囲です。\n"
               + $"- フォルダ: {List(policy.Folders, "（なし）")}\n"
               + $"- アプリとウィンドウ: {List(policy.Apps, "（なし）")}\n"
               + $"- シェルのコマンド: {List(policy.ShellCommands, "（なし。シェルは止まっています）")}\n"
               + $"- 切ってある動詞: {off}";
    }

    static string? CheckDemand(AccessPolicy policy, AccessDemand demand) => demand switch
    {
        AccessDemand.Path p => CheckPath(policy, p.What, p.Value),
        AccessDemand.App a => CheckApp(policy, a),
        AccessDemand.Shell s => CheckShell(policy, s),
        AccessDemand.Verb v => policy.DisabledVerbCategories.Contains(v.Category)
            ? $"{v.What}は、切ってある動詞のカテゴリ「{VerbCategories.Label(v.Category)}」に入っています"
            : null,
        AccessDemand.Unscoped u => $"{u.What}: {u.Reason}",
        AccessDemand.Nothing => null,
        _ => $"{demand.What}は範囲で判定できない形です",
    };

    static string? CheckApp(AccessPolicy policy, AccessDemand.App app)
    {
        if (policy.Apps.Any(entry => MatchesApp(entry, app.Identity))) return null;
        // スクリプトは、許可したフォルダの中に置いてある分も当てる。
        // フォルダの許可はファイルの読み書きだけでなく、その中身を
        // 動かすことまで含む、という読み方だ。実行ファイル（.exe）は
        // 対象にしない。フォルダを書いただけで中身の .exe が全部
        // 起動できる形にはしないためで、スクリプトは「書いて動かす物」
        // としてフォルダの許可に寄せる。
        if (app.Identity.ExecutablePath is { Length: > 0 } target
            && IsScriptPath(target)
            && policy.Folders.Any(f => ScopePath.IsInside(target, f)))
            return null;
        return $"{app.What}の相手 {app.Identity.Describe()} は、許可したアプリとウィンドウに入っていません";
    }

    static string? CheckPath(AccessPolicy policy, string what, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return $"{what}のパスがありません。許可したフォルダの中の絶対パスで指定してください";
        if (!ScopePath.IsAbsolute(path))
            return $"{what}のパス「{path}」は絶対パスではありません。許可したフォルダの中の絶対パスで指定してください";
        if (policy.ProtectedPaths.Any(p => ScopePath.IsInside(path, p)))
            return $"{what}のパス「{path}」は wake-muse 自身の設定の置き場なので、範囲に入っていても触れません";
        return policy.Folders.Any(f => ScopePath.IsInside(path, f))
            ? null
            : $"{what}のパス「{path}」は、許可したフォルダの外です";
    }

    // ── アプリの照合 ─────────────────────────────────────────────────────────
    // 書き方は3通り。パス（区切りを含む）は実行ファイルの場所と一致、
    // "chrome.exe" の形はプロセス名と一致、それ以外の素の文字列は
    // プロセス名との一致か、題名・表示名への包含で当てる。題名で書けると
    // 「YouTube だけ」のような絞り方ができる。
    //
    // スクリプトファイル（.py / .ps1 / .bat / .cmd / .vbs / .js）は
    // 4つ目の書き方で、インタプリタ（python など）ではなくスクリプト
    // 自身で当てる。相手の素性にある実行ファイルがスクリプト自身なら
    // パスで一致、インタプリタ経由の相手は題名・表示名にスクリプトが
    // 出ている場合だけ当てる。インタプリタ側（python.exe そのもの）は
    // スクリプトの書き方では絶対に当たらない。当たると、登録した
    // スクリプト以外の任意のスクリプトまで通ってしまうためだ。

    /// <summary>スクリプトファイルかどうかを拡張子で見る。</summary>
    public static bool IsScriptPath(string? path)
    {
        var name = ScopePath.FileName(path);
        return ScriptExtensions.Any(ext =>
            name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    static readonly string[] ScriptExtensions =
        { ".py", ".ps1", ".bat", ".cmd", ".vbs", ".js" };

    /// <summary>
    /// パスで登録されたスクリプトそのものか。素のファイル名での登録は
    /// ここでは数えない。同名のスクリプトがどこにあっても通る形に
    /// なるためで、ファイルに触る判定（シェルの引数など）で使う。
    /// </summary>
    public static bool IsRegisteredScript(AccessPolicy policy, string path) =>
        IsScriptPath(path) && policy.Apps.Any(entry =>
        {
            var e = entry.Trim().Trim('"');
            return IsScriptPath(e)
                   && (e.Contains('\\') || e.Contains('/'))
                   && ScopePath.SamePath(e, path);
        });

    public static bool MatchesApp(string entry, AppIdentity id)
    {
        entry = entry.Trim().Trim('"');
        if (entry.Length == 0) return false;
        var process = StripExe(id.Process);
        var exeName = StripExe(ScopePath.FileName(id.ExecutablePath));
        if (IsScriptPath(entry))
        {
            if (entry.Contains('\\') || entry.Contains('/'))
            {
                return id.ExecutablePath is { Length: > 0 } exe
                       && ScopePath.SamePath(entry, exe)
                       || Contains(id.Title, entry) || Contains(id.Label, entry)
                       || Contains(id.Title, ScopePath.FileName(entry))
                       || Contains(id.Label, ScopePath.FileName(entry));
            }
            return Same(entry, ScopePath.FileName(id.ExecutablePath))
                   || Contains(id.Title, entry) || Contains(id.Label, entry);
        }
        if (entry.Contains('\\') || entry.Contains('/'))
        {
            return id.ExecutablePath is { Length: > 0 } exe
                   && ScopePath.SamePath(entry, exe);
        }
        if (entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || entry.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var name = StripExe(entry);
            return Same(name, process) || Same(name, exeName)
                   || Same(entry, ScopePath.FileName(id.ExecutablePath));
        }
        return Same(entry, process) || Same(entry, exeName)
               || Contains(id.Title, entry) || Contains(id.Label, entry);
    }

    static bool Same(string? a, string? b) =>
        a is { Length: > 0 } && b is { Length: > 0 }
        && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    static bool Contains(string? text, string entry) =>
        text is { Length: > 0 } && text.Contains(entry, StringComparison.OrdinalIgnoreCase);

    static string? StripExe(string? name) =>
        name is null ? null
        : name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4]
        : name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? name[..^4]
        : name;

    // ── シェル ───────────────────────────────────────────────────────────────

    static string? CheckShell(AccessPolicy policy, AccessDemand.Shell shell)
    {
        if (policy.ShellCommands.Count == 0)
            return "シェルは止まっています。範囲がオンの間、シェルは許可したコマンドの頭を書いた分だけ通ります";
        if (ShellLine.Parse(shell.Command) is not { } line)
            return "シェルのコマンドは1つだけにしてください。連結（; &）、パイプ（|）、"
                   + "リダイレクト（> <）、部分式（$(...)）、変数展開（$...）、改行、"
                   + "エンコード済みスクリプトの受け渡しは範囲では判定できないため受けません。"
                   + "許可したコマンドで始まる素の1行で送ってください";
        if (!policy.ShellCommands.Any(head => ShellLine.StartsWithHead(line, head)))
            return $"シェルのコマンド「{line.Tokens[0]}」は、許可したコマンドの頭に入っていません";
        if (CheckPath(policy, "シェルの作業場所", shell.WorkingDirectory) is { } cwdProblem)
            return cwdProblem + "。作業場所（cwd）は許可したフォルダの中を明示してください";

        // 引数に書かれたパスも見る。作業場所だけ見ると、
        // git -C <外> や --output=<外> で簡単に外へ出られるためだ。
        // ただし「アプリとウィンドウ」にパスで登録したスクリプト自身は
        // 別扱いにする。python script.py や powershell -File script.ps1
        // の形で動かすのがスクリプトの登録の意味なので、フォルダの外に
        // 置いてあっても、そのスクリプトだけは引数として通す。登録して
        // いないスクリプトは、同じインタプリタでも今までどおり
        // フォルダの判定で止まる。インタプリタ自体が丸ごと通る形では
        // ない（登録として数えるのはスクリプトのパスだけ）。
        foreach (var token in line.Tokens.Skip(1))
        {
            foreach (var candidate in ShellLine.PathCandidates(token))
            {
                var absolute = ScopePath.IsAbsolute(candidate)
                    ? candidate
                    : ScopePath.Combine(shell.WorkingDirectory!, candidate);
                if (IsRegisteredScript(policy, absolute)) continue;
                if (CheckPath(policy, "シェルの引数", absolute) is { } problem)
                    return problem;
            }
        }
        return null;
    }
}

/// <summary>
/// パスの正規化と包含判定。文字列の前処理だけで比べると ".." で外へ
/// 出られるので、区切りごとに畳んでから比べる。実在する部分は
/// シンボリックリンク（ジャンクション含む）を解決し、許可フォルダの
/// 中のリンクから外を指す道も塞ぐ。存在しない末尾は畳んだ形のまま
/// 付ける（これから作るファイルの判定に要る）。
///
/// Windows のパス（C:\... / UNC）と POSIX のパスの両方を読む。
/// アプリは Windows で動くが、判定そのものは OS に寄せない。
/// </summary>
public static class ScopePath
{
    public static bool IsAbsolute(string path)
    {
        path = path.Trim().Trim('"');
        return Regex.IsMatch(path, @"^[A-Za-z]:[\\/]")
               || path.StartsWith(@"\\") || path.StartsWith("//")
               || path.StartsWith('/');
    }

    public static string FileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = path.Trim().Trim('"').TrimEnd('\\', '/');
        var i = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
        return i >= 0 ? p[(i + 1)..] : p;
    }

    public static string Combine(string basePath, string relative) =>
        basePath.TrimEnd('\\', '/') + (IsWindowsStyle(basePath) ? "\\" : "/") + relative;

    static bool IsWindowsStyle(string path) =>
        Regex.IsMatch(path.Trim(), @"^[A-Za-z]:") || path.StartsWith(@"\\");

    public static bool SamePath(string a, string b)
    {
        var (ra, sa) = Normalize(a);
        var (rb, sb) = Normalize(b);
        return RootEquals(ra, rb) && sa.Count == sb.Count
               && sa.Zip(sb).All(p => SegmentEquals(ra, p.First, p.Second));
    }

    /// <summary>path が folder そのものか、その配下か。</summary>
    public static bool IsInside(string path, string folder)
    {
        if (!IsAbsolute(path) || !IsAbsolute(folder)) return false;
        var (rp, sp) = Normalize(path);
        var (rf, sf) = Normalize(folder);
        return RootEquals(rp, rf) && sp.Count >= sf.Count
               && sf.Zip(sp).All(p => SegmentEquals(rf, p.First, p.Second));
    }

    static bool RootEquals(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // Windows のパスは大文字小文字を区別しない。POSIX は区別する
    // （Windows 上で動いているときの "/" 始まりは今のドライブの話なので区別しない）。
    static bool SegmentEquals(string root, string a, string b) =>
        a.Equals(b, root == "/" && !OperatingSystem.IsWindows()
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>根（"C:" / "//server/share" / "/"）と、畳んでリンクを解決した区切り。</summary>
    public static (string Root, IReadOnlyList<string> Segments) Normalize(string path)
    {
        path = path.Trim().Trim('"');
        // \\?\C:\... の長パス表記と \\.\ は素の形へ戻す
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path[4..];
        string root;
        string rest;
        var drive = Regex.Match(path, @"^([A-Za-z]:)[\\/]?(.*)$", RegexOptions.Singleline);
        if (drive.Success && !path.StartsWith(@"\\"))
        {
            root = drive.Groups[1].Value.ToUpperInvariant();
            rest = drive.Groups[2].Value;
        }
        else if (path.StartsWith(@"\\") || path.StartsWith("//"))
        {
            var parts = path.TrimStart('\\', '/').Split(new[] { '\\', '/' },
                StringSplitOptions.RemoveEmptyEntries);
            root = "//" + string.Join("/", parts.Take(2)).ToLowerInvariant();
            rest = string.Join("/", parts.Skip(2));
        }
        else
        {
            root = "/";
            rest = path.TrimStart('/');
        }

        var segments = new List<string>();
        foreach (var part in rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            // Windows は末尾のドットと空白を落として解釈する。"secret. " で
            // 別の名前に見せかける道を、比べる前に同じ形へ寄せる
            segments.Add(root == "/" && !OperatingSystem.IsWindows()
                ? part : part.TrimEnd('.', ' '));
        }
        segments.RemoveAll(s => s.Length == 0);
        return ResolveLinks(root, segments);
    }

    /// <summary>
    /// 実在する最も深い先祖までリンクを解決する。解決先が別のドライブや
    /// 共有なら根ごと替わる。読めない・存在しない場合は畳んだ形のまま。
    /// </summary>
    static (string, IReadOnlyList<string>) ResolveLinks(string root, List<string> segments)
    {
        // この OS で意味の無い形（Linux 上の C:\... 等）は実在確認をしない
        var native = OperatingSystem.IsWindows() || root == "/";
        if (!native) return (root, segments);
        for (var depth = segments.Count; depth >= 0; depth--)
        {
            var candidate = ToNative(root, segments.Take(depth));
            try
            {
                FileSystemInfo? info = Directory.Exists(candidate)
                    ? new DirectoryInfo(candidate)
                    : File.Exists(candidate) ? new FileInfo(candidate) : null;
                if (info is null) continue;
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null)
                {
                    // 先祖にリンクが混ざっていないかは1段ずつでないと分からない。
                    // 最深の実在分から根へ向けて、リンクの段を探す
                    var linked = DeepestLink(root, segments, depth);
                    if (linked is null) return (root, segments);
                    (depth, target) = linked.Value;
                }
                var (targetRoot, targetSegments) = NormalizeLexical(target.FullName);
                return (targetRoot, targetSegments.Concat(segments.Skip(depth)).ToList());
            }
            catch
            {
                return (root, segments);   // 読めない場所は畳んだ形で判定する
            }
        }
        return (root, segments);
    }

    static (int Depth, FileSystemInfo Target)? DeepestLink(
        string root, List<string> segments, int depth)
    {
        for (var d = depth - 1; d >= 1; d--)
        {
            var candidate = ToNative(root, segments.Take(d));
            FileSystemInfo? info = Directory.Exists(candidate)
                ? new DirectoryInfo(candidate)
                : File.Exists(candidate) ? new FileInfo(candidate) : null;
            if (info?.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                return (d, target);
        }
        return null;
    }

    static (string, IReadOnlyList<string>) NormalizeLexical(string path)
    {
        // ResolveLinks へ戻ると循環し得るので、解決済みの実体は畳むだけにする
        var saved = path;
        var drive = Regex.Match(saved.Trim().Trim('"'), @"^([A-Za-z]:)[\\/]?(.*)$", RegexOptions.Singleline);
        if (drive.Success && !saved.StartsWith(@"\\"))
            return (drive.Groups[1].Value.ToUpperInvariant(),
                Fold(drive.Groups[2].Value, windows: true));
        if (saved.StartsWith(@"\\") || saved.StartsWith("//"))
        {
            var parts = saved.TrimStart('\\', '/').Split(new[] { '\\', '/' },
                StringSplitOptions.RemoveEmptyEntries);
            return ("//" + string.Join("/", parts.Take(2)).ToLowerInvariant(),
                Fold(string.Join("/", parts.Skip(2)), windows: true));
        }
        return ("/", Fold(saved.TrimStart('/'), windows: OperatingSystem.IsWindows()));
    }

    static List<string> Fold(string rest, bool windows)
    {
        var segments = new List<string>();
        foreach (var part in rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(windows ? part.TrimEnd('.', ' ') : part);
        }
        segments.RemoveAll(s => s.Length == 0);
        return segments;
    }

    static string ToNative(string root, IEnumerable<string> segments)
    {
        var sep = Path.DirectorySeparatorChar;
        var tail = string.Join(sep, segments);
        if (root == "/") return sep + tail;
        if (root.StartsWith("//"))
            return @"\\" + root[2..].Replace('/', '\\') + (tail.Length > 0 ? "\\" + tail : "");
        return root + sep + tail;
    }
}

/// <summary>
/// シェルの1行の読み取り。PowerShell の -Command へ渡る文字列を、
/// 「1つのコマンドとその引数」として読める形だけ受け付ける。
/// 引用符の外の ; &amp; | ` &lt; &gt; ( ) { } $ # と改行、二重引用符の中の
/// $ と ` は、別のコマンドや展開を忍び込ませる口なので受けない。
/// 単引用符の中は PowerShell でも文字どおりなので、そのまま通す。
/// </summary>
public static class ShellLine
{
    public sealed record Line(IReadOnlyList<string> Tokens);

    public static Line? Parse(string? command)
    {
        var text = (command ?? "").Trim();
        if (text.Length == 0) return null;
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var has = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\n' or '\r') return null;
            if (char.IsWhiteSpace(c))
            {
                if (has) { tokens.Add(current.ToString()); current.Clear(); has = false; }
                continue;
            }
            has = true;
            if (c == '\'')
            {
                // 単引用符。'' が引用符そのもの
                i++;
                var closed = false;
                while (i < text.Length)
                {
                    if (text[i] == '\'')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\'') { current.Append('\''); i += 2; continue; }
                        closed = true;
                        break;
                    }
                    current.Append(text[i++]);
                }
                if (!closed) return null;
                continue;
            }
            if (c == '"')
            {
                i++;
                var closed = false;
                while (i < text.Length)
                {
                    if (text[i] == '"') { closed = true; break; }
                    if (text[i] is '$' or '`') return null;   // 展開とエスケープ
                    current.Append(text[i++]);
                }
                if (!closed) return null;
                continue;
            }
            if (c is ';' or '&' or '|' or '`' or '<' or '>' or '(' or ')' or '{' or '}' or '$' or '#')
                return null;
            current.Append(c);
        }
        if (has) tokens.Add(current.ToString());
        if (tokens.Count == 0) return null;
        // エンコード済みスクリプトは中身が判定できない。頭が許可されていても受けない
        var shellItself = ScopePath.FileName(tokens[0]);
        if ((shellItself.StartsWith("powershell", StringComparison.OrdinalIgnoreCase)
             || shellItself.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase))
            && tokens.Skip(1).Any(t => t.StartsWith("-enc", StringComparison.OrdinalIgnoreCase)
                                       || t.StartsWith("-com", StringComparison.OrdinalIgnoreCase)
                                       || t.Equals("-c", StringComparison.OrdinalIgnoreCase)))
            return null;
        return new Line(tokens);
    }

    /// <summary>
    /// 許可した頭で始まるか。頭も同じ読み方で割るので、"git status" や
    /// "C:\tools\git.exe log" が書ける。コマンド名はパスで書かれていても
    /// ファイル名で当て、頭がパスなら場所まで一致を求める。
    /// </summary>
    public static bool StartsWithHead(Line line, string head)
    {
        if (Parse(head.Trim()) is not { } wanted || wanted.Tokens.Count > line.Tokens.Count)
            return false;
        var want = wanted.Tokens[0];
        var got = line.Tokens[0];
        var nameOk = want.Contains('\\') || want.Contains('/')
            ? ScopePath.SamePath(want, got)
            : StripExe(ScopePath.FileName(want)).Equals(
                StripExe(ScopePath.FileName(got)), StringComparison.OrdinalIgnoreCase);
        return nameOk && wanted.Tokens.Skip(1).Zip(line.Tokens.Skip(1))
            .All(p => p.First.Equals(p.Second, StringComparison.OrdinalIgnoreCase));
    }

    static string StripExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4]
        : name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ? name[..^4]
        : name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ? name[..^4]
        : name;

    /// <summary>
    /// 引数1つから、パスとして判定すべき部分を出す。絶対パスそのもの、
    /// --output=C:\... のような = の右、".." で上がる相対パスが対象で、
    /// URL や素の単語は対象にしない。
    /// </summary>
    public static IEnumerable<string> PathCandidates(string token)
    {
        var values = new List<string> { token };
        var eq = token.IndexOf('=');
        if (eq > 0 && eq + 1 < token.Length) values.Add(token[(eq + 1)..]);
        // -oC:\... のように旗へくっついた絶対パス
        var glued = Regex.Match(token, @"^-{1,2}[A-Za-z]+([A-Za-z]:[\\/].*)$");
        if (glued.Success) values.Add(glued.Groups[1].Value);
        foreach (var value in values.Distinct())
        {
            var v = value.Trim().Trim('"', '\'');
            if (v.Length == 0) continue;
            if (Regex.IsMatch(v, @"^[A-Za-z][A-Za-z0-9+.-]*://")) continue;   // URL
            if (ScopePath.IsAbsolute(v)) { yield return v; continue; }
            var parts = v.Split(new[] { '\\', '/' });
            if (parts.Any(p => p == "..")) yield return v;
        }
    }
}
