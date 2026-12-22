using System.Text.Json;
using WakeMuse.Native;
using Clipboard = System.Windows.Clipboard;   // OS のクリップボード。窓の部品ではない

namespace WakeMuse.Services;

/// <summary>
/// kind=input の payload（JSON の操作列）を user32 SendInput で順に実行する。
/// 操作: click / move / scroll / type / key / wait / waitTitle / waitElement /
/// clickElement / capture。座標は仮想デスクトップ全体の絶対物理ピクセル
/// （capture の target=all の画像座標と一致）。
/// type は短文を Unicode 入力で送り、長文（21文字以上）はクリップボード貼り付けにする。
/// 貼り付け時は元のクリップボード（テキストのみ）を退避し、終わったら復元する。
/// waitTitle / waitElement は条件待ち（固定の wait の置き換え）、clickElement は
/// 名前で UI 要素を特定して中心をクリックする（座標当てを外さないため）。
/// capture は列の途中で画面を撮影し、結果の添付として返す（複数ある場合は最後）。
/// 一連の操作を1コマンドで流す「シナリオ実行」のための拡張。
/// </summary>
public static class InputExecutor
{
    /// <summary>クリップボードは画面のスレッドからしか触れない。受け口が起動時に渡す。</summary>
    internal static IUiThread? Ui { get; set; }

    const int ClipboardPasteThreshold = 20;
    const int MaxWaitMs = 60000;
    const int MaxConditionTimeoutMs = 120000;

    /// <summary>capture 操作の要求（ブリッジ側が ScreenCaptureService で実行する）。</summary>
    public sealed record CaptureRequest(string? Target, int MaxWidth, string? Format);

    /// <summary>input の実行結果。Attachment は capture 操作があった場合の画像。</summary>
    public sealed record Result(int ExitCode, string Stdout, string Stderr,
        byte[]? Attachment, string AttachmentName);

    public static async Task<Result> ExecuteAsync(string? payload,
        Func<CaptureRequest, (byte[] Bytes, int Width, int Height)>? captureFunc = null)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return new Result(-1, "", "input の payload が空です", null, "");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (Exception ex)
        {
            return new Result(-1, "", "payload の JSON 解析に失敗しました: " + ex.Message, null, "");
        }

        using (doc)
        {
            var ops = new List<JsonElement>();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in doc.RootElement.EnumerateArray())
                    ops.Add(element);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                ops.Add(doc.RootElement);
            }
            else
            {
                return new Result(-1, "", "payload は操作の配列（または単一の操作オブジェクト）で指定してください", null, "");
            }

            // scroll の基準位置。move / click で更新し、無ければ現在位置相当として 0,0 を使う
            var cursorX = 0;
            var cursorY = 0;
            var stdout = "";
            byte[]? attachment = null;
            var attachmentName = "";
            try
            {
                foreach (var op in ops)
                {
                    var name = GetString(op, "op")?.Trim().ToLowerInvariant();
                    switch (name)
                    {
                        case "move":
                            cursorX = GetInt(op, "x", cursorX);
                            cursorY = GetInt(op, "y", cursorY);
                            NativeInput.MoveTo(cursorX, cursorY);
                            break;
                        case "click":
                            cursorX = GetInt(op, "x", cursorX);
                            cursorY = GetInt(op, "y", cursorY);
                            NativeInput.Click(cursorX, cursorY,
                                GetString(op, "button")?.Trim().ToLowerInvariant() ?? "left",
                                GetBool(op, "double"));
                            await Task.Delay(30);
                            break;
                        case "scroll":
                            NativeInput.Scroll(cursorX, cursorY, GetInt(op, "dy", 0));
                            break;
                        case "type":
                            await TypeTextAsync(GetString(op, "text") ?? "");
                            break;
                        case "key":
                            PressCombo(GetString(op, "keys") ?? "");
                            break;
                        case "wait":
                            await Task.Delay(Math.Clamp(GetInt(op, "ms", 0), 0, MaxWaitMs));
                            break;
                        case "waittitle":
                        {
                            var contains = GetString(op, "contains") ?? "";
                            var timeout = Math.Clamp(GetInt(op, "timeoutMs", 10000), 0, MaxConditionTimeoutMs);
                            if (!await WaitTitleAsync(contains, timeout))
                                return new Result(-1, stdout,
                                    $"waitTitle がタイムアウトしました（{timeout}ms）: {contains}",
                                    attachment, attachmentName);
                            break;
                        }
                        case "waitelement":
                        {
                            var elementName = GetString(op, "name") ?? "";
                            var timeout = Math.Clamp(GetInt(op, "timeoutMs", 10000), 0, MaxConditionTimeoutMs);
                            if (!await WaitElementAsync(elementName, GetString(op, "id"), timeout))
                                return new Result(-1, stdout,
                                    $"waitElement がタイムアウトしました（{timeout}ms）: {elementName}",
                                    attachment, attachmentName);
                            break;
                        }
                        case "clickelement":
                        {
                            var elementName = GetString(op, "name") ?? "";
                            var center = await Task.Run(() =>
                                UiAutomationService.FindForegroundElementCenter(elementName, GetString(op, "id")));
                            if (center is null)
                                return new Result(-1, stdout,
                                    $"clickElement: 要素が見つかりませんでした: {elementName}",
                                    attachment, attachmentName);
                            cursorX = center.Value.X;
                            cursorY = center.Value.Y;
                            NativeInput.Click(cursorX, cursorY,
                                GetString(op, "button")?.Trim().ToLowerInvariant() ?? "left",
                                GetBool(op, "double"));
                            await Task.Delay(30);
                            break;
                        }
                        case "capture":
                        {
                            if (captureFunc is null)
                                return new Result(-1, stdout, "capture はこの経路では使えません", attachment, attachmentName);
                            var format = GetString(op, "format");
                            var shot = captureFunc(new CaptureRequest(
                                GetString(op, "target"), Math.Max(0, GetInt(op, "maxWidth", 0)), format));
                            attachment = shot.Bytes;
                            attachmentName = string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase)
                                ? "capture-input.jpg"
                                : "capture-input.png";
                            stdout = $"画面キャプチャを取得しました（{shot.Width}x{shot.Height}）";
                            break;
                        }
                        default:
                            return new Result(-1, stdout, $"未知の操作です: {name ?? "(空)"}", attachment, attachmentName);
                    }
                }
            }
            catch (Exception ex)
            {
                return new Result(-1, stdout, "入力操作に失敗しました: " + ex.Message, attachment, attachmentName);
            }

            return new Result(0, stdout, "", attachment, attachmentName);
        }
    }

    // タイトルに contains を含むトップレベルウィンドウが出るまで待つ（条件待ち）。
    // 題名しか見ないので列挙は軽い方（実行ファイルは開かない）。200msごとに
    // 最大120秒繰り返す経路で、全窓の MainModule を開いていたのが元の重さだ
    static async Task<bool> WaitTitleAsync(string contains, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            try
            {
                foreach (var window in Native.WindowProbe.TopLevelWindows())
                {
                    if (window.Title.Contains(contains, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                /* 照会の失敗は次のポーリングで回復を試す */
            }

            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(200);
        }
    }

    // 前面ウィンドウに名前（または AutomationId）の UI 要素が出るまで待つ（条件待ち）。
    // 走査は当たらない回ほど木を全部歩いて重いので、次の走査までは
    // かかった時間に応じて空ける。固定の300msだと、数秒かかる画面では
    // 待ちの間ずっと走査しっぱなしになって、相手のアプリと CPU を取り合う。
    // 速い画面（普段の回）は今までどおり300ms間隔のままだ
    static async Task<bool> WaitElementAsync(string name, string? automationId, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var started = Environment.TickCount64;
            var found = await Task.Run(() => UiAutomationService.FindForegroundElementCenter(name, automationId));
            if (found is not null) return true;
            if (DateTime.UtcNow >= deadline) return false;
            var took = Environment.TickCount64 - started;
            // 占有率をだいたい半分までに抑える。上限があるのは、1回が極端に
            // 重かった回でも要素が出てから気づくまでを長くしすぎないため
            await Task.Delay((int)Math.Clamp(took, 300, 1500));
        }
    }

    static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        }

        return null;
    }

    static int GetInt(JsonElement element, string name, int fallback)
    {
        if (element.ValueKind != JsonValueKind.Object) return fallback;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out var value))
                return value;
        }

        return fallback;
    }

    static bool GetBool(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return prop.Value.GetBoolean();
        }

        return false;
    }

    static async Task TypeTextAsync(string text)
    {
        if (text.Length == 0) return;
        if (text.Length <= ClipboardPasteThreshold)
        {
            NativeInput.TypeUnicode(text);
            return;
        }

        // 長文はクリップボード経由（Ctrl+V）。元のテキストは退避して復元する
        string? saved = null;
        var hadText = false;
        await OnUiAsync(() =>
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    saved = Clipboard.GetText();
                    hadText = true;
                }

                Clipboard.SetText(text);
            }
            catch
            {
                /* 退避に失敗しても貼り付け自体は試す */
            }
        });
        NativeInput.Chord(new ushort[] { 0x11 }, 0x56); // Ctrl+V
        await Task.Delay(150);
        await OnUiAsync(() =>
        {
            try
            {
                if (hadText && saved is not null) Clipboard.SetText(saved);
                else Clipboard.Clear();
            }
            catch
            {
                /* 復元失敗は入力結果に影響しない */
            }
        });
    }

    static async Task OnUiAsync(Action action)
    {
        if (Ui is not { IsCurrent: false } ui)
        {
            action();
            return;
        }

        await ui.RunAsync(action);
    }

    static void PressCombo(string keys)
    {
        var parts = keys.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            throw new FormatException("key の keys が空です");

        var modifiers = new List<ushort>();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!TryMapKey(parts[i], out var modifier) || !IsModifier(parts[i]))
                throw new FormatException($"修飾キーとして解釈できません: {parts[i]}");
            modifiers.Add(modifier);
        }

        if (!TryMapKey(parts[^1], out var key))
            throw new FormatException($"キー名を解釈できません: {parts[^1]}");

        if (modifiers.Count == 0) NativeInput.PressKey(key);
        else NativeInput.Chord(modifiers, key);
    }

    static bool IsModifier(string token) => token.Trim().ToLowerInvariant() is
        "ctrl" or "control" or "alt" or "shift" or "win" or "windows" or "lwin" or "rwin";

    static bool TryMapKey(string token, out ushort vk)
    {
        vk = 0;
        var name = token.Trim().ToLowerInvariant();
        switch (name)
        {
            case "ctrl": case "control": vk = 0x11; return true;
            case "alt": vk = 0x12; return true;
            case "shift": vk = 0x10; return true;
            case "win": case "windows": case "lwin": vk = 0x5B; return true;
            case "rwin": vk = 0x5C; return true;
            case "enter": case "return": vk = 0x0D; return true;
            case "esc": case "escape": vk = 0x1B; return true;
            case "tab": vk = 0x09; return true;
            case "space": vk = 0x20; return true;
            case "backspace": vk = 0x08; return true;
            case "delete": case "del": vk = 0x2E; return true;
            case "insert": case "ins": vk = 0x2D; return true;
            case "home": vk = 0x24; return true;
            case "end": vk = 0x23; return true;
            case "pageup": case "pgup": vk = 0x21; return true;
            case "pagedown": case "pgdn": vk = 0x22; return true;
            case "up": vk = 0x26; return true;
            case "down": vk = 0x28; return true;
            case "left": vk = 0x25; return true;
            case "right": vk = 0x27; return true;
            case "capslock": vk = 0x14; return true;
            case "printscreen": case "prtsc": vk = 0x2C; return true;
        }

        if (name.Length == 2 && name[0] == 'f'
            && int.TryParse(name.AsSpan(1), out var f) && f is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + f - 1);
            return true;
        }

        if (name.Length == 1)
        {
            var ch = name[0];
            if (ch is >= 'a' and <= 'z') { vk = (ushort)(0x41 + ch - 'a'); return true; }
            if (ch is >= '0' and <= '9') { vk = (ushort)(0x30 + ch - '0'); return true; }
        }

        return false;
    }
}
