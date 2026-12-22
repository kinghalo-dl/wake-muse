using System.Text.Json;
using System.Windows.Automation;
using WakeMuse.Core;
using WakeMuse.Native;

namespace WakeMuse.Services;

/// <summary>
/// kind=uia 用。UI Automation でウィンドウ配下のコントロールを列挙し、
/// 名前・AutomationId・クラス・種別・矩形（仮想画面の物理ピクセル）を JSON で返す。
/// 座標を全体キャプチャから目測する代わりに、要素を直接狙えるようにするのが目的。
/// payload（JSON）:
///   根の指定: {"pid":...} か {"title_contains":...} か {"foreground":true}。指定が無ければ前面。
///   mode: "all" は全トップレベルウィンドウ（遅いので明示されたときだけ）
///   maxDepth: 子要素を辿る深さ（既定 6、最大 10）
///   maxElements: 返す要素数の上限（既定 150、最大 400）
///   maxVisited: 歩く要素数の上限（既定 4000、最大 20000）
///   timeoutMs: 走査の時間の上限（既定 8000、最大 30000）
///   nameContains: 指定時は名前がこれを含む要素だけを返す（大きな画面の絞り込み用）
/// 返す要素は「名前か AutomationId があるもの」と「操作系の種別」に限る（無名の
/// 装飾要素は落とす）。rect は [x, y, width, height]。
///
/// 返す数の上限だけでは走査は止まらない。名前で絞って当たらない回は
/// 0件のまま木を全部歩くので、歩いた数と時間でも打ち切る
/// （UiWalkBudget）。打ち切った回は配列の最後に
/// {"_truncated":true,"_reason":...} を1件足す。配列の形は今までと
/// 同じで、要素として読む側は name の無いこの1件を飛ばせる。黙って
/// 部分結果を返すと「その要素は無い」という嘘になるため、印は必ず残す。
/// </summary>
public static class UiAutomationService
{
    static readonly HashSet<string> InteractiveTypes = new(StringComparer.Ordinal)
    {
        "Button", "Edit", "ComboBox", "ListItem", "MenuItem", "Hyperlink", "CheckBox",
        "RadioButton", "TabItem", "Document", "TreeItem", "DataItem", "Slider", "Spinner",
        "SplitButton", "MenuBar", "ToolBar", "StatusBar", "Window", "List", "Tree",
        "DataGrid", "Table", "Header", "Thumb", "Calendar", "ProgressBar", "ScrollBar",
    };

    public static async Task<(int ExitCode, string Stdout, string Stderr)> ExecuteAsync(string? payload)
    {
        var mode = "foreground";
        var maxDepth = 6;
        var maxElements = 150;
        var maxVisited = UiWalkBudget.DefaultMaxVisited;
        var timeoutMs = UiWalkBudget.DefaultTimeoutMs;
        string? nameContains = null;
        int? pid = null; string? titleContains = null;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (GetString(root, "mode")?.Trim().ToLowerInvariant() == "all") mode = "all";
                maxDepth = Math.Clamp(GetInt(root, "maxDepth", maxDepth), 1, 10);
                maxElements = Math.Clamp(GetInt(root, "maxElements", maxElements), 1, 400);
                maxVisited = Math.Clamp(GetInt(root, "maxVisited", maxVisited), 100, 20000);
                timeoutMs = Math.Clamp(GetInt(root, "timeoutMs", timeoutMs), 500, 30000);
                nameContains = GetString(root, "nameContains");
                pid = GetInt(root, "pid", 0) is > 0 and var p2 ? p2 : null;
                titleContains = GetString(root, "title_contains") ?? GetString(root, "titleContains");
            }
            catch
            {
                return (-1, "", "uia の payload の JSON 解析に失敗しました");
            }
        }

        try
        {
            var json = await Task.Run(() => Run(mode, maxDepth, maxElements, nameContains, pid,
                titleContains, new UiWalkBudget(maxVisited, timeoutMs, () => Environment.TickCount64)));
            return (0, json, "");
        }
        catch (Exception ex)
        {
            return (-1, "", "UI 要素の取得に失敗しました: " + ex.Message);
        }
    }

    /// <summary>
    /// 前面ウィンドウ配下から、名前が nameContains を含む（または AutomationId が
    /// 一致する）最初の要素を探し、その矩形の中心（仮想画面ピクセル）を返す。
    /// kind=input の clickElement / waitElement 用。見つからなければ null。
    /// </summary>
    public static (int X, int Y)? FindForegroundElementCenter(string nameContains, string? automationId = null)
    {
        var foreground = WindowProbe.ForegroundHandle();
        if (foreground == IntPtr.Zero) return null;
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(foreground);
        }
        catch
        {
            return null;
        }

        if (root is null) return null;
        // 探す側も上限付き。waitElement はこの走査を繰り返すので、1回が
        // 分単位になると待ちの期限も緊急停止も走査の終わりまで効かない。
        // 上限で打ち切った回は「無い」ではなく「歩き切れなかった」ので、
        // ログにだけ残す（呼ぶ側の形は今までどおり null）
        var budget = new UiWalkBudget(UiWalkBudget.FindMaxVisited, UiWalkBudget.FindTimeoutMs,
            () => Environment.TickCount64);
        var found = Find(root, 0, 8, nameContains, automationId, budget);
        if (found is null && budget.TruncatedBy is { } why)
            StateLog.Miss("uia", "find-" + why,
                $"visited={budget.Visited} ms={budget.ElapsedMs}");
        else if (found is not null) StateLog.Found("uia");
        if (found is null) return null;
        try
        {
            var rect = found.Current.BoundingRectangle;
            if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return null;
            return ((int)Math.Round(rect.X + rect.Width / 2), (int)Math.Round(rect.Y + rect.Height / 2));
        }
        catch
        {
            return null;
        }
    }

    static AutomationElement? Find(AutomationElement element, int depth, int maxDepth,
        string nameContains, string? automationId, UiWalkBudget budget)
    {
        if (!budget.TryVisit()) return null;
        try
        {
            var current = element.Current;
            var name = current.Name ?? "";
            var id = current.AutomationId ?? "";
            var nameOk = nameContains.Length == 0
                         || name.Contains(nameContains, StringComparison.OrdinalIgnoreCase);
            var idOk = automationId is null || id == automationId;
            if (nameOk && idOk && (name.Length > 0 || id.Length > 0)) return element;
            if (depth >= maxDepth) return null;
            foreach (AutomationElement child in element.FindAll(TreeScope.Children, Condition.TrueCondition))
            {
                var hit = Find(child, depth + 1, maxDepth, nameContains, automationId, budget);
                if (hit is not null) return hit;
            }
        }
        catch
        {
            /* 読めない要素は飛ばす */
        }

        return null;
    }

    static string Run(string mode, int maxDepth, int maxElements, string? nameContains,
        int? pid, string? titleContains, UiWalkBudget budget)
    {
        var results = new List<Dictionary<string, object?>>();
        var count = 0;

        var roots = new List<AutomationElement>();
        if (pid is not null || titleContains is not null)
        {
            foreach (var window in WindowProbe.TopLevelWindows()
                         .Where(w => (pid is null || w.ProcessId == pid)
                             && (titleContains is null
                                 || w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))))
            {
                try
                {
                    var element = AutomationElement.FromHandle(window.Handle);
                    if (element is not null) roots.Add(element);
                }
                catch { /* 消えたウィンドウは飛ばす */ }
            }
            if (roots.Count == 0) return "[]";
        }
        else if (mode == "all")
        {
            foreach (var window in WindowProbe.TopLevelWindows())
            {
                try
                {
                    var element = AutomationElement.FromHandle(window.Handle);
                    if (element is not null) roots.Add(element);
                }
                catch { /* 消えたウィンドウは飛ばす */ }
            }
        }
        else
        {
            var foreground = WindowProbe.ForegroundHandle();
            if (foreground == IntPtr.Zero) return "[]";
            var element = AutomationElement.FromHandle(foreground);
            if (element is null) return "[]";
            roots.Add(element);
        }

        foreach (var root in roots)
        {
            Walk(root, 0, maxDepth, maxElements, nameContains, results, ref count, budget);
            if (count >= maxElements || budget.TruncatedBy is not null) break;
        }

        // 返す数の上限で止まった回も、歩く上限で止まった回も、どちらも
        // 部分結果だ。理由を分けて残す（前者は絞れば済み、後者は根を
        // 名指しするか上限を上げる必要がある）
        var reason = budget.TruncatedBy ?? (count >= maxElements ? "elements" : null);
        if (reason is not null)
        {
            results.Add(new Dictionary<string, object?>
            {
                ["_truncated"] = true,
                ["_reason"] = reason,
                ["_visited"] = budget.Visited,
                ["_maxVisited"] = budget.MaxVisited,
                ["_elapsedMs"] = budget.ElapsedMs,
                ["_roots"] = roots.Count,
                ["_note"] = "上限に達したので、ここに無い要素が画面に無いとは言えません。"
                            + "pid か title_contains で根を名指しするか、nameContains で絞るか、"
                            + "maxVisited / timeoutMs を上げてください。",
            });
            Log.Write($"uia truncated reason={reason} visited={budget.Visited} "
                      + $"returned={count} roots={roots.Count} ms={budget.ElapsedMs}");
        }
        return JsonSerializer.Serialize(results);
    }

    static void Walk(AutomationElement element, int depth, int maxDepth, int maxElements,
        string? nameContains, List<Dictionary<string, object?>> results, ref int count,
        UiWalkBudget budget)
    {
        if (count >= maxElements || !budget.TryVisit()) return;
        try
        {
            var current = element.Current;
            var name = current.Name ?? "";
            var automationId = current.AutomationId ?? "";
            var type = current.ControlType?.ProgrammaticName ?? "";
            if (type.StartsWith("ControlType.", StringComparison.Ordinal))
                type = type["ControlType.".Length..];

            var nameMatches = nameContains is null
                              || name.Contains(nameContains, StringComparison.OrdinalIgnoreCase);
            if (nameMatches && (name.Length > 0 || automationId.Length > 0 || InteractiveTypes.Contains(type)))
            {
                var item = new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["type"] = type,
                    ["depth"] = depth,
                };
                if (automationId.Length > 0) item["id"] = automationId;
                var className = current.ClassName ?? "";
                if (className.Length > 0) item["class"] = className;
                try
                {
                    var rect = current.BoundingRectangle;
                    if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0)
                        item["rect"] = new[]
                        {
                            (int)Math.Round(rect.X), (int)Math.Round(rect.Y),
                            (int)Math.Round(rect.Width), (int)Math.Round(rect.Height),
                        };
                }
                catch { /* 矩形が取れない要素は rect 無しで返す */ }

                results.Add(item);
                count++;
            }

            if (depth >= maxDepth) return;
            var children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement child in children)
            {
                if (count >= maxElements || budget.TruncatedBy is not null) return;
                Walk(child, depth + 1, maxDepth, maxElements, nameContains, results, ref count, budget);
            }
        }
        catch
        {
            /* 読めない要素は飛ばして兄弟を続ける */
        }
    }

    static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        }

        return null;
    }

    static int GetInt(JsonElement root, string name, int fallback)
    {
        if (root.ValueKind != JsonValueKind.Object) return fallback;
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out var value))
                return value;
        }

        return fallback;
    }
}
