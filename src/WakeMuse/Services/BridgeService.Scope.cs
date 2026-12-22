using System.Drawing;
using System.Text.Json;
using WakeMuse.BridgeEngine;
using WakeMuse.Native;

namespace WakeMuse.Services;

/// <summary>
/// 「触ってよい範囲」へ渡す申告の組み立て。判定そのものは
/// BridgeEngine の AccessScope が実行の直前に1か所で行い、ここは
/// 「この命令は何に触るか」を今の画面の状態から言い表すだけだ。
/// 範囲がオフのときはエンジンがここを呼ばないので、ウィンドウの
/// 照会も含めて今までの動きには何も足さない。
///
/// 相手の決め方は操作ごとに素直な方へ寄せてある。
///
/// - 撮影は、写る矩形に実際に描かれているウィンドウ全部が相手。
///   壁紙とタスクバー（Progman / Shell_TrayWnd）と wake-muse 自身は
///   数えない。数えると、許可したアプリだけを撮ることすらできなくなる。
/// - 入力は、クリックとスクロールがその座標にあるウィンドウ、文字と
///   キーと要素クリックが前面のウィンドウ。wake-muse 自身への入力は
///   範囲に入っていても断る。設定画面を合成入力で触って範囲そのものを
///   外す道になるためだ。シナリオの途中で開いた窓までは追わないので、
///   範囲がオンの間は短いシナリオに分けるのが正しい使い方になる。
/// - UIA の mode=all は全ウィンドウの走査なので、範囲では言い表せない。
/// - 動詞は、再生・音量・天気・状態と一覧・音声の設定をカテゴリで見て、
///   アプリを開く・URLを開く・前面化・終了はアプリの範囲、メモは
///   フォルダの範囲に従わせる。
/// </summary>
public sealed partial class BridgeService
{
    /// <summary>設定をエンジンの判定が読む形へ。変更がその場で効くよう、呼ぶたびに組む。</summary>
    internal AccessPolicy CurrentAccessPolicy()
    {
        if (!S.AccessScopeEnabled) return AccessPolicy.Off;
        var off = new HashSet<string>();
        if (!S.AccessVerbMedia) off.Add(VerbCategories.Media);
        if (!S.AccessVerbVolume) off.Add(VerbCategories.Volume);
        if (!S.AccessVerbWeather) off.Add(VerbCategories.Weather);
        if (!S.AccessVerbStatus) off.Add(VerbCategories.Status);
        if (!S.AccessVerbVoice) off.Add(VerbCategories.Voice);
        return new AccessPolicy
        {
            Enabled = true,
            Folders = S.AccessFolders.ToList(),
            Apps = S.AccessApps.ToList(),
            ShellCommands = S.AccessShellCommands.ToList(),
            DisabledVerbCategories = off,
            // 設定の置き場。ここを書けると範囲そのものを外せてしまう
            ProtectedPaths = new[] { AppPaths.Root },
        };
    }

    /// <summary>
    /// 温めの定期確認にも範囲を効かせる。定期確認は命令ではないので
    /// エンジンを通らず、放っておくと範囲を入れた後もブラウザを
    /// 開き続けてしまう。判定は同じ AccessScope を使う。
    /// </summary>
    internal bool WarmTargetAllowed(WakeMuse.VoiceVerbs.WarmTarget target)
    {
        var policy = CurrentAccessPolicy();
        if (!policy.Enabled) return true;
        return AccessScope.Check(policy, new AccessSubject(
            new AccessDemand.Verb("温める先", VerbCategories.Media),
            BrowserDemand("温める先を開く", target.BrowserPath, target.Process)), "verb").Allowed;
    }

    AccessSubject? DescribeAccess(MuseCommand cmd)
    {
        var demands = new List<AccessDemand>();
        switch (cmd.Kind)
        {
            case "capture":
                var request = ParseCaptureRequest(cmd.Payload);
                demands.AddRange(CaptureDemands(
                    ScreenCaptureService.BoundsFor(request.Target, _shellHandle, request.Rect)));
                break;
            case "input":
                demands.AddRange(InputDemands(cmd.Payload));
                break;
            case "uia":
                demands.AddRange(UiaDemands(cmd.Payload));
                break;
            case "file":
                demands.Add(new AccessDemand.Path("ファイルの保存先", PayloadText(cmd.Payload, "path") ?? ""));
                break;
            case "verb":
                demands.AddRange(VerbDemands(cmd.Payload));
                break;
            case "shell":
                demands.Add(new AccessDemand.Shell("シェル", cmd.Command, cmd.Cwd));
                break;
            default:
                // 知らない kind は門で落ちているはずだが、ここへ来たら通さない
                demands.Add(new AccessDemand.Unscoped(cmd.Kind,
                    "この種類の命令は範囲で判定できません"));
                break;
        }
        return new AccessSubject(demands);
    }

    // ── ウィンドウの素性 ─────────────────────────────────────────────────────

    // プロセス名は実行ファイルのパスから切り出す。列挙で既に開いたPIDを
    // Process.GetProcessById で開き直して ProcessName を聞く分が、撮影の
    // たびに写り込む窓の数だけ積み上がっていた。渡す窓は実行ファイルまで
    // 取ったもの（Describe か WithExecutable 経由）に限る
    static AppIdentity IdentityOf(WindowInfo w) => new(
        Process: WindowProbe.ProcessNameOf(w),
        ExecutablePath: w.Executable is { Length: > 0 } e && e.Contains('\\') ? e : null,
        Title: w.Title);

    static bool IsOwn(WindowInfo w) => w.ProcessId == Environment.ProcessId;

    /// <summary>入力の相手。自分自身は範囲に入っていても断る。</summary>
    static AccessDemand InputTarget(string what, IntPtr handle)
    {
        if (WindowProbe.Describe(handle) is not { } w)
            return new AccessDemand.Unscoped(what,
                "相手のウィンドウを特定できませんでした。許可したアプリを前面に出してから、短い操作に分けて送ってください");
        return IsOwn(w)
            ? new AccessDemand.Unscoped(what,
                "wake-muse 自身への入力は、範囲がオンの間は受けません。設定を触って範囲そのものを外す道になるためです")
            : new AccessDemand.App(what, IdentityOf(w));
    }

    IEnumerable<AccessDemand> CaptureDemands(Rectangle bounds)
    {
        var found = false;
        // 列挙は軽い方で、実行ファイルは写り込むと分かった窓の分だけ開く。
        // 覚え書きはこの命令の判定の間だけ（PID の再利用をまたがない）
        var seen = new Dictionary<int, string>();
        foreach (var w in WindowProbe.TopLevelWindows())
        {
            if (!WindowProbe.IsOnScreen(w.Handle) || IsOwn(w)) continue;
            // 壁紙とタスクバー。数えると撮影そのものができなくなる
            if (w.Class is "Progman" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "WorkerW")
                continue;
            if (WindowProbe.RectOf(w.Handle) is not { } r || r.W <= 4 || r.H <= 4) continue;
            if (!new Rectangle(r.X, r.Y, r.W, r.H).IntersectsWith(bounds)) continue;
            found = true;
            yield return new AccessDemand.App("撮影に写り込むウィンドウ",
                IdentityOf(WindowProbe.WithExecutable(w, seen)));
        }
        // 何も写っていない絵（壁紙だけ）は、誰にも触らないので通す。
        // 申告が空だとエンジンが申告漏れとして断るため、明示する
        if (!found)
            yield return new AccessDemand.Nothing("撮影（写り込むウィンドウなし）");
    }

    // ── 入力 ─────────────────────────────────────────────────────────────────

    IEnumerable<AccessDemand> InputDemands(string? payload)
    {
        var ops = new List<JsonElement>();
        try
        {
            using var doc = JsonDocument.Parse(payload ?? "");
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                ops.AddRange(doc.RootElement.EnumerateArray().Select(e => e.Clone()));
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                ops.Add(doc.RootElement.Clone());
        }
        catch { ops = null!; }
        if (ops is null)
        {
            yield return new AccessDemand.Unscoped("入力",
                "操作列を読めませんでした。範囲がオンの間は、読めない操作列は実行しません");
            yield break;
        }

        int x = 0, y = 0;
        var seen = new HashSet<string>();
        foreach (var op in ops)
        {
            var name = GetString(op, "op")?.Trim().ToLowerInvariant() ?? "";
            AccessDemand? demand = null;
            switch (name)
            {
                case "move":
                    x = GetInt(op, "x", x); y = GetInt(op, "y", y);
                    break;   // 動かすだけでは何にも触らない
                case "wait":
                    break;
                case "click":
                    x = GetInt(op, "x", x); y = GetInt(op, "y", y);
                    demand = InputTarget($"クリック（{x},{y}）", WindowProbe.RootAtPoint(x, y));
                    break;
                case "scroll":
                    demand = InputTarget($"スクロール（{x},{y}）", WindowProbe.RootAtPoint(x, y));
                    break;
                case "type":
                case "key":
                case "waitelement":
                case "clickelement":
                    demand = InputTarget("文字とキーの入力", WindowProbe.ForegroundHandle());
                    break;
                case "waittitle":
                    // 出てくるのを待つだけ。題名が許可の書き方に当たるかで見る
                    demand = new AccessDemand.App("ウィンドウを待つ",
                        new AppIdentity(Title: GetString(op, "contains")));
                    break;
                case "capture":
                    var target = GetString(op, "target");
                    foreach (var d in CaptureDemands(
                                 ScreenCaptureService.BoundsFor(target, _shellHandle)))
                        if (seen.Add(d.ToString()!)) yield return d;
                    break;
                default:
                    demand = new AccessDemand.Unscoped($"入力の操作「{name}」",
                        "この操作は範囲で判定できません");
                    break;
            }
            if (demand is not null && seen.Add(demand.ToString()!)) yield return demand;
        }
        if (seen.Count == 0)
            yield return new AccessDemand.Nothing("入力（待ちと移動だけ）");
    }

    IEnumerable<AccessDemand> UiaDemands(string? payload)
    {
        string? mode = null, titleContains = null;
        int? pid = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                mode = GetString(root, "mode")?.Trim().ToLowerInvariant();
                pid = GetInt(root, "pid", 0) is > 0 and var p ? p : null;
                titleContains = GetString(root, "title_contains") ?? GetString(root, "titleContains");
            }
            catch { mode = "\0"; }
            if (mode == "\0")
            {
                yield return new AccessDemand.Unscoped("UI要素の取得",
                    "payload を読めませんでした。範囲がオンの間は実行しません");
                yield break;
            }
        }
        if (pid is not null || titleContains is not null)
        {
            // 根探しは題名とPIDだけ。当たった窓の素性だけ後から開く
            var hits = WindowProbe.TopLevelWindows()
                .Where(w => (pid is null || w.ProcessId == pid)
                            && (titleContains is null
                                || w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (hits.Count == 0)
            {
                yield return new AccessDemand.App("UI要素の取得",
                    new AppIdentity(Title: titleContains));
                yield break;
            }
            var seen = new Dictionary<int, string>();
            foreach (var w in hits)
                yield return IsOwn(w)
                    ? new AccessDemand.Nothing("UI要素の取得（wake-muse 自身）")
                    : new AccessDemand.App("UI要素の取得",
                        IdentityOf(WindowProbe.WithExecutable(w, seen)));
            yield break;
        }
        if (mode == "all")
        {
            yield return new AccessDemand.Unscoped("UI要素の取得（mode=all）",
                "全ウィンドウの走査は範囲で言い表せません。pid か title_contains で、許可したアプリを名指ししてください");
            yield break;
        }
        var foreground = WindowProbe.Describe(WindowProbe.ForegroundHandle());
        yield return foreground is null
            ? new AccessDemand.Unscoped("UI要素の取得", "前面のウィンドウを特定できませんでした")
            : IsOwn(foreground)
                ? new AccessDemand.Nothing("UI要素の取得（wake-muse 自身）")
                : new AccessDemand.App("UI要素の取得", IdentityOf(foreground));
    }

    // ── 動詞 ─────────────────────────────────────────────────────────────────

    IEnumerable<AccessDemand> VerbDemands(string? payload)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(payload ?? "");
            root = doc.RootElement.Clone();
        }
        catch { root = default; }
        if (root.ValueKind == JsonValueKind.Undefined)
        {
            yield return new AccessDemand.Unscoped("動詞",
                "payload を読めませんでした。範囲がオンの間は実行しません");
            yield break;
        }
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("steps", out var steps)
            && steps.ValueKind == JsonValueKind.Array)
        {
            // ルーチンは全部の手を先に見る。3手目が範囲外なら、1手目も走らせない
            foreach (var step in steps.EnumerateArray())
                foreach (var d in OneVerb(step)) yield return d;
            yield break;
        }
        foreach (var d in OneVerb(root)) yield return d;
    }

    IEnumerable<AccessDemand> OneVerb(JsonElement element)
    {
        var verb = GetString(element, "verb")?.Trim() ?? "";
        var args = element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty("args", out var a)
                   && a.ValueKind == JsonValueKind.Object ? a : default;
        string? Text(string name) => args.ValueKind == JsonValueKind.Object ? GetString(args, name) : null;

        if (verb.StartsWith("media.", StringComparison.Ordinal))
        {
            yield return new AccessDemand.Verb(verb, VerbCategories.Media);
            yield break;
        }
        if (verb.StartsWith("volume.", StringComparison.Ordinal))
        {
            yield return new AccessDemand.Verb(verb, VerbCategories.Volume);
            yield break;
        }
        switch (verb)
        {
            case "weather":
                yield return new AccessDemand.Verb(verb, VerbCategories.Weather);
                break;
            case "status" or "window.list" or "app.list" or "inventory.collect" or "warm.status":
                // 状態と一覧は、許可していない窓の題名まで返す。切れるようにしてある
                yield return new AccessDemand.Verb(verb, VerbCategories.Status);
                break;
            case "voice.wait" or "voice.sensitivity":
                yield return new AccessDemand.Verb(verb, VerbCategories.Voice);
                break;
            case "call.end":
                // 自分の通話を終わらせるだけ。相手のある操作ではないので
                // 範囲の対象にしない（自分の窓を触る話とも違う）
                yield return new AccessDemand.Nothing(verb);
                break;
            case "memo.add":
                yield return new AccessDemand.Path("メモの書き先", Text("path") ?? "");
                break;
            case "app.open":
                foreach (var d in OpenAppDemands(args)) yield return d;
                break;
            case "url.open":
                var browserPath = Text("browser_path");
                if (browserPath is null && args.ValueKind == JsonValueKind.Object
                    && args.TryGetProperty("browser_target", out var bt)
                    && bt.ValueKind == JsonValueKind.Object)
                    browserPath = GetString(bt, "path");
                yield return BrowserDemand("URLを開く", browserPath, null);
                break;
            case "window.focus" or "window.close":
                var title = Text("title_contains");
                var pid = args.ValueKind == JsonValueKind.Object
                          && GetInt(args, "pid", 0) is > 0 and var p ? p : (int?)null;
                var hit = WindowProbe.TopLevelWindows().FirstOrDefault(w =>
                    (pid is null || w.ProcessId == pid)
                    && (title is null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase))
                    && (pid is not null || title is not null));
                yield return hit is null
                    ? new AccessDemand.App(verb, new AppIdentity(Title: title))
                    : IsOwn(hit)
                        ? new AccessDemand.Unscoped(verb,
                            "wake-muse 自身のウィンドウは、範囲がオンの間は動詞でも触れません")
                        : new AccessDemand.App(verb,
                            IdentityOf(WindowProbe.WithExecutable(hit, new Dictionary<int, string>())));
                break;
            case "warm.set":
                yield return new AccessDemand.Verb(verb, VerbCategories.Media);
                if (Text("url") is not null)
                    yield return BrowserDemand("温める先を開く", Text("browser_path"), Text("process"));
                break;
            case "warm.now":
                yield return new AccessDemand.Verb(verb, VerbCategories.Media);
                if (VoiceRuntime.Services.Warmer.Target is { } target)
                    yield return BrowserDemand("温める先を開く", target.BrowserPath, target.Process);
                break;
            default:
                yield return new AccessDemand.Unscoped(verb.Length == 0 ? "動詞" : verb,
                    "この動詞は範囲で判定できる形になっていません");
                break;
        }
    }

    IEnumerable<AccessDemand> OpenAppDemands(JsonElement args)
    {
        string? path = null, appId = null, uri = null, type = null, arguments = null, cwd = null;
        string? Text(string name) => args.ValueKind == JsonValueKind.Object ? GetString(args, name) : null;
        path = Text("path"); appId = Text("app_id"); arguments = Text("args"); cwd = Text("cwd");
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            type = GetString(t, "type")?.Trim().ToLowerInvariant();
            path = GetString(t, "path") ?? path;
            appId = GetString(t, "app_id") ?? appId;
            uri = GetString(t, "uri");
            arguments = GetString(t, "arguments") ?? arguments;
            cwd = GetString(t, "working_dir") ?? cwd;
        }
        if (type == "folder" && path is not null)
        {
            // フォルダを開くのはフォルダの範囲。エクスプローラーを
            // アプリに書かせると、どこでも開ける形になってしまう
            yield return new AccessDemand.Path("開くフォルダ", path);
        }
        else
        {
            yield return new AccessDemand.App("アプリを開く", new AppIdentity(
                Process: Text("process"),
                ExecutablePath: path,
                Label: Text("label") ?? Text("query") ?? appId ?? uri));
        }
        if (cwd is { Length: > 0 })
            yield return new AccessDemand.Path("アプリの作業場所", cwd);
        // 引数に書かれた絶対パスも見る。許可したアプリで範囲外の
        // ファイルを開く道を、シェルの引数と同じ扱いにする
        if (arguments is { Length: > 0 } && ShellLine.Parse("x " + arguments) is { } line)
            foreach (var token in line.Tokens.Skip(1))
                foreach (var candidate in ShellLine.PathCandidates(token))
                    if (ScopePath.IsAbsolute(candidate))
                        yield return new AccessDemand.Path("アプリの引数", candidate);
    }

    /// <summary>
    /// ブラウザを開く相手。パスが無ければ既定のブラウザをレジストリから
    /// 引く。引けなければ「ブラウザ」という曖昧な相手では通さない。
    /// </summary>
    static AccessDemand BrowserDemand(string what, string? browserPath, string? process)
    {
        var path = browserPath is { Length: > 0 } ? browserPath : DefaultBrowserPath();
        return path is null && process is null
            ? new AccessDemand.Unscoped(what,
                "開くブラウザを特定できませんでした。browser_path で、許可したブラウザを名指ししてください")
            : new AccessDemand.App(what, new AppIdentity(Process: process, ExecutablePath: path));
    }

    static string? DefaultBrowserPath()
    {
        try
        {
            using var choice = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            if (choice?.GetValue("ProgId") is not string progId) return null;
            using var command = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(
                $@"{progId}\shell\open\command");
            if (command?.GetValue(null) is not string raw) return null;
            var text = raw.Trim();
            if (text.StartsWith('"'))
            {
                var end = text.IndexOf('"', 1);
                return end > 1 ? text[1..end] : null;
            }
            var space = text.IndexOf(' ');
            return space > 0 ? text[..space] : text;
        }
        catch { return null; }
    }

    static string? PayloadText(string? payload, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload ?? "");
            return GetString(doc.RootElement, name);
        }
        catch { return null; }
    }
}
