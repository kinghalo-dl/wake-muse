namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 「今開いた窓はどれか」の判定。Win32 から切り離してあるので、実機なしで
/// 試せる。窓の一覧は開く前と後で控え、増えた窓を主、既存窓の変化を従に
/// 見る。前面の題名では当てない。
///
/// 前面で当てていた頃の失敗がこのファイルの理由だ（2026-12-20 実機）。
/// 既に動いている Chrome に --new-window を渡すと、窓は約200msで出るのに
/// Windows のフォアグラウンド制限で前面にはならず、前面は元の窓の
/// ままだ。前面の変化だけを待つ作りでは、その窓を一度も特定できないまま
/// 待ち上限まで待ち、無関係な前面の題名を結果へ入れることになる。
///
/// 判定の順番は強い証拠から。
///   0 new_window        増えた窓で、頼まれた相手のプロセス（相手が
///                       分からない起動では、増えた窓そのもの）
///   1 title_changed /   既存窓の題名が変わった、または既存窓が前面へ
///     existing_raised   来た・最小化から戻った。タブとして開いた回と、
///                       単一インスタンスのアプリが既存窓で受けた回
///   2 new_other_process 増えた窓だが別のプロセス。起動役や更新の
///                       仕組みを挟んで実体が変わるアプリ用
///   3 existing_match    変化は見えなかったが、頼まれた相手の窓が居る。
///                       最後の受け皿で、前面へ出す対象としては正しいが、
///                       今の頼みで開いた証拠にはならない
///
/// 弱い候補をいつ受け入れるか（新しい窓をあと少し待つか）は呼び側の
/// 時間の話なので、ここは候補と強さだけを返す。
/// </summary>
public sealed record WindowSnapshotEntry(
    long Hwnd, string Title, string? Process, int Pid, string? ClassName,
    bool Minimized, WindowRect? Rect, string? Monitor)
{
    public Dictionary<string, object?> ToJson() => new()
    {
        ["hwnd"] = Hwnd,
        ["title"] = Title,
        ["process"] = Process,
        ["pid"] = Pid,
        ["minimized"] = Minimized,
        ["monitor"] = Monitor,
        ["rect"] = Rect?.ToJson(),
    };

    /// <summary>
    /// 本命の窓らしい大きさと題名があるか。起動画面や空の補助窓は
    /// ここで外れるので、呼び側は本命が続けて出るのを少し待てる。
    /// </summary>
    public bool LooksLikeMainWindow =>
        Title.Length > 0 && (Rect is null || Minimized
                             || (Rect.Width >= 320 && Rect.Height >= 160));
}

public sealed record IdentifiedWindow(WindowSnapshotEntry Window, string How, int Rank)
{
    /// <summary>今の頼みで開いた・動いたと言える証拠があるか。</summary>
    public bool EvidenceOfOpen => Rank <= 2;
}

public static class WindowIdentification
{
    /// <summary>
    /// 頼まれた相手にはならない窓。シェルの補助窓とドラッグの絵は、
    /// 開く操作と無関係に出たり消えたりする。
    /// </summary>
    static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "TextInputHost", "ShellExperienceHost", "StartMenuExperienceHost",
        "SearchHost", "SearchUI", "Widgets", "WidgetService", "LockApp",
        "ShellHost", "ctfmon", "sihost",
    };

    static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SysDragImage", "tooltips_class32", "Shell_TrayWnd", "Progman",
        "WorkerW", "Button", "IME", "MSCTFIME UI",
    };

    public static bool IsCandidate(WindowSnapshotEntry w, int ownPid) =>
        w.Hwnd != 0 && w.Pid != ownPid
        && (w.Process is null || !ShellProcesses.Contains(w.Process))
        && (w.ClassName is null || !ShellClasses.Contains(w.ClassName))
        && (w.Title.Length > 0 || w.Process is not null);

    static bool Matches(WindowSnapshotEntry w, IReadOnlyCollection<string> expected) =>
        w.Process is not null
        && expected.Any(e => string.Equals(e, w.Process, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 今の一覧で一番強い候補を返す。<paramref name="now"/> の並びは
    /// Z順（前面に近い順）を保つこと。同じ強さなら前のものを取る。
    /// </summary>
    /// <param name="expected">頼まれた相手のプロセス名。分からなければ空。</param>
    /// <param name="allowExisting">変化の証拠が無い既存窓まで受け入れるか。
    /// 待ち上限まで見た後の最後の1回だけ true にする。</param>
    public static IdentifiedWindow? Find(
        IReadOnlyDictionary<long, WindowSnapshotEntry> before,
        IReadOnlyList<WindowSnapshotEntry> now,
        long foregroundBefore, long foregroundNow,
        IReadOnlyCollection<string> expected, int ownPid,
        bool allowExisting = false)
    {
        var candidates = now.Where(w => IsCandidate(w, ownPid)).ToList();
        var fresh = candidates.Where(w => !before.ContainsKey(w.Hwnd)).ToList();

        if (expected.Count > 0)
        {
            // 起動画面が本命より前に居ることがあるので、本命らしい方を先に取る
            if (fresh.Where(w => Matches(w, expected))
                    .OrderByDescending(w => w.LooksLikeMainWindow).FirstOrDefault() is { } mine)
                return new IdentifiedWindow(mine, "new_window", 0);
        }
        else if (fresh.Where(w => w.Title.Length > 0)
                     .OrderByDescending(w => w.LooksLikeMainWindow).FirstOrDefault() is { } any)
        {
            // 相手のプロセスが分からない起動（既定ブラウザ、URI、
            // アプリID）では、題名のある新しい窓が一番強い証拠になる
            return new IdentifiedWindow(any, "new_window", 0);
        }

        foreach (var w in candidates)
        {
            if (!before.TryGetValue(w.Hwnd, out var was)) continue;
            if (expected.Count > 0 && !Matches(w, expected)) continue;
            // タブとして開いた回は窓が増えず、題名だけが変わる
            if (w.Title.Length > 0 && w.Title != was.Title)
                return new IdentifiedWindow(w, "title_changed", 1);
            if ((w.Hwnd == foregroundNow && w.Hwnd != foregroundBefore)
                || (was.Minimized && !w.Minimized))
                return new IdentifiedWindow(w, "existing_raised", 1);
        }

        if (expected.Count > 0
            && fresh.FirstOrDefault(w => w.Title.Length > 0) is { } other)
            return new IdentifiedWindow(other, "new_other_process", 2);

        if (allowExisting && expected.Count > 0)
        {
            var existing = ExistingMatch(now, expected, ownPid, foregroundNow);
            if (existing is not null)
                return new IdentifiedWindow(existing, "existing_match", 3);
        }

        return null;
    }

    /// <summary>
    /// 既に開いている相手の窓。前面に居ればそれ、無ければ Z順で最初の
    /// 最小化していない窓、それも無ければ最小化している分を取る。
    /// MainWindowHandle 1つに頼ると、窓を複数持つアプリで本人が
    /// 使っていた窓と違うものを出すことがある。
    /// </summary>
    public static WindowSnapshotEntry? ExistingMatch(
        IReadOnlyList<WindowSnapshotEntry> now,
        IReadOnlyCollection<string> expected, int ownPid, long foregroundNow = 0)
    {
        if (expected.Count == 0) return null;
        var mine = now.Where(w => IsCandidate(w, ownPid) && Matches(w, expected)
                                  && w.Title.Length > 0).ToList();
        return mine.FirstOrDefault(w => w.Hwnd == foregroundNow)
               ?? mine.FirstOrDefault(w => !w.Minimized)
               ?? mine.FirstOrDefault();
    }
}
