using System.Text.Encodings.Web;
using System.Text.Json;

namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 音声動詞の公開型。仕様の正本は docs/verb-interface.md で、戻り値の形は
/// 手元の do.py（PowerShell 経路）と揃えてある。
///
/// 約束事は3つだけだ。「コマンド完了」で返さず何がどうなったかを構造で返す。
/// 失敗も同じ形で返す（読めない payload と知らない動詞だけが致命扱い）。
/// 部分的な失敗は degraded に残し、止まっていないものを止まったと書かない。
///
/// ここに制限は焼き込まない。アプリが断るのは知らない動詞、読めない引数、
/// 有効期限を過ぎた命令だけになる。
/// </summary>
public sealed record VerbError(string Code, string Message, string? Hint = null, bool Retryable = false);

public sealed record VerbResult
{
    public required bool Ok { get; init; }
    public required string Verb { get; init; }
    /// <summary>分岐の正本。成功なら "ok"、そうでなければ error.code と同じ値。</summary>
    public string Status => Ok ? "ok" : Error?.Code ?? "app_error";
    public Dictionary<string, object?> Data { get; init; } = new();
    public VerbError? Error { get; init; }
    public List<string> Degraded { get; init; } = new();
    public long Ms { get; init; }
    /// <summary>
    /// 読めない payload と知らない動詞。統合側はレコード自体を failed にする。
    /// それ以外の失敗は「命令としては処理が終わった」ので done のまま返す。
    /// </summary>
    public bool Fatal { get; init; }

    public static VerbResult Success(string verb, Dictionary<string, object?>? data = null,
        IEnumerable<string>? degraded = null) => new()
    {
        Ok = true,
        Verb = verb,
        Data = data ?? new(),
        Degraded = degraded?.ToList() ?? new(),
    };

    public static VerbResult Fail(string verb, string code, string message,
        string? hint = null, bool retryable = false,
        Dictionary<string, object?>? data = null, bool fatal = false,
        IEnumerable<string>? degraded = null) => new()
    {
        Ok = false,
        Verb = verb,
        Data = data ?? new(),
        Error = new VerbError(code, message, hint, retryable),
        Fatal = fatal,
        Degraded = degraded?.ToList() ?? new(),
    };

    /// <summary>
    /// 中継へ書く形。result の verb_result と stdout の JSON で同じものを使う。
    /// 複数手は data.steps に加えて最上位の steps にも置く（送る側が
    /// どちらを見ても手ごとの結果が読めるように）。
    /// </summary>
    public Dictionary<string, object?> ToJson()
    {
        var json = new Dictionary<string, object?>
        {
            ["ok"] = Ok,
            ["status"] = Status,
            ["verb"] = Verb,
            ["data"] = Data,
            ["error"] = Error is null ? null : new Dictionary<string, object?>
            {
                ["code"] = Error.Code,
                ["message"] = Error.Message,
                ["hint"] = Error.Hint,
                ["retryable"] = Error.Retryable,
            },
            ["degraded"] = Degraded,
            ["ms"] = Ms,
        };
        if (Data.TryGetValue("steps", out var steps)) json["steps"] = steps;
        return json;
    }

    /// <summary>人の読む1行。結果 JSON の human に同梱する。</summary>
    public string HumanLine()
    {
        if (Verb == "steps" && Data.TryGetValue("steps", out var steps) && steps is List<object?> list)
        {
            var bad = list.OfType<Dictionary<string, object?>>()
                .Count(s => s.TryGetValue("ok", out var ok) && ok is false);
            return bad == 0
                ? $"{list.Count}手、終わりました（{Ms}ms）"
                : $"{list.Count}手のうち{bad}手が失敗しました（{Ms}ms）";
        }

        if (!Ok)
            return $"{Verb} は失敗しました: {Error?.Code} {Error?.Message}（{Ms}ms）";
        object? Value(string key) => Data.TryGetValue(key, out var v) ? v : null;
        // 成功した回は「〇〇しました。」だけ。画面から拾った題名も検証の
        // 但し書きも入れない。題名や特定した窓は data に全部残っていて、
        // ここは人の読む1行にすぎないが、読み上げの材料にもなるので
        // do.py の say と同じ線で書く
        var what = Verb switch
        {
            _ when Verb.StartsWith("media.", StringComparison.Ordinal) && Degraded.Contains("result_unverified")
                => "操作は送りましたが、効いたかは分かりませんでした",
            "media.stop" or "media.pause" => "止めました",
            "media.resume" or "media.play" => "再生しました",
            "media.next" => "次の曲にしました",
            "media.prev" => "前の曲に戻しました",
            "media.seek" => "送りました",
            "media.now" => "今の再生を取りました",
            "volume.get" => $"音量は{Value("volume")}%です",
            "volume.mute" => Value("muted") is true ? "音を消しました" : "音を戻しました",
            "volume.up" => "音量を上げました",
            "volume.down" => "音量を下げました",
            _ when Verb.StartsWith("volume.", StringComparison.Ordinal) => $"音量を{Value("volume_after")}%にしました",
            "app.open" => Value("verified") is false
                ? Value("window") is not null
                    ? "開きましたが、前に出せませんでした"
                    : "開く操作はしましたが、窓が見つかりませんでした"
                : Value("already_running") is true ? "前に出しました" : "開きました",
            "url.open" => Value("verified") is false
                ? Value("window") is not null
                    ? "開きましたが、前に出せませんでした"
                    : "開く操作はしましたが、窓が見つかりませんでした"
                : "開きました",
            "window.focus" => Value("verified") is false || Degraded.Contains("foreground_denied")
                ? "前に出せませんでした" : "前に出しました",
            "window.close" => Value("asked_to_save") is true
                ? "保存の確認が出ているので、そこで止めています"
                : Value("closed") is false ? "閉じませんでした" : "閉じました",
            "memo.add" => "メモしました",
            "app.list" => $"アプリは{Value("count")}件あります",
            "status" => "状態を取りました",
            "weather" => "天気を取りました",
            "voice.wait" => Value("written") is true
                ? "言い終わりの待ちを変えました"
                : $"言い終わりの待ちは既定の{Value("scale")}倍です",
            "voice.sensitivity" => Value("written") is true
                ? "合言葉の感度を変えました" : "合言葉の感度を取りました",
            _ => $"{Verb} が終わりました",
        };
        if (Degraded.Count > 0) what += $"（ただし {string.Join(", ", Degraded)}）";
        return $"{what}（{Ms}ms）";
    }
}

/// <summary>引数が読めない。送る側の間違いなので bad_args で返す。</summary>
public sealed class BadArgsException(string message) : Exception(message);

/// <summary>args オブジェクトの読み取り。型が違えば黙って既定値にせず bad_args にする。</summary>
public sealed class VerbArgs
{
    readonly JsonElement _root;
    readonly bool _present;

    public VerbArgs(JsonElement? root)
    {
        if (root is { ValueKind: JsonValueKind.Object } element)
        {
            _root = element;
            _present = true;
        }
        else if (root is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            throw new BadArgsException("args は JSON オブジェクトで指定してください");
        }
    }

    JsonElement? Find(string name) =>
        _present && _root.TryGetProperty(name, out var value)
        && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value : null;

    public bool Has(string name) => Find(name) is not null;

    public string? Text(string name) => Find(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.String } v => v.GetString(),
        { } v => throw new BadArgsException($"{name} は文字列で指定してください（{v.ValueKind}）"),
    };

    public string RequireText(string name) =>
        Text(name) is { Length: > 0 } s ? s : throw new BadArgsException($"{name} が要ります");

    public double? Number(string name) => Find(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.Number } v when v.TryGetDouble(out var n) => n,
        { } v => throw new BadArgsException($"{name} は数値で指定してください（{v.ValueKind}）"),
    };

    public int? Int(string name) => Number(name) is { } n ? (int)Math.Round(n) : null;

    public bool? Flag(string name) => Find(name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { } v => throw new BadArgsException($"{name} は真偽値で指定してください（{v.ValueKind}）"),
    };

    /// <summary>[x, y, w, h] の矩形。台帳の実測 rect がそのまま来る。負の座標もそのまま使う。</summary>
    public WindowRect? Rect(string name = "monitor_rect")
    {
        if (Find(name) is not { } value) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 4
            || value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.Number))
            throw new BadArgsException($"{name} は [x, y, w, h] の数値4つで指定してください");
        var n = value.EnumerateArray().Select(e => (int)Math.Round(e.GetDouble())).ToArray();
        if (n[2] <= 0 || n[3] <= 0)
            throw new BadArgsException($"{name} の幅と高さは正の数にしてください");
        return new WindowRect(n[0], n[1], n[2], n[3]);
    }

    public JsonElement? Raw(string name) => Find(name);
}

public sealed record WindowRect(int X, int Y, int Width, int Height)
{
    public List<object?> ToJson() => new() { X, Y, Width, Height };
}

// ── OS 側の部品（インターフェースの後ろ。テストでは偽物を差す） ─────────────

/// <summary>再生セッション1つ分。State は playing / paused / stopped / closed / opened / changing / unknown。</summary>
public sealed record MediaSessionInfo(
    string App, string? Title, string? Artist, string? Album, string State,
    double? PositionSec, double? DurationSec, bool Current)
{
    public Dictionary<string, object?> ToJson() => new()
    {
        ["app"] = App,
        ["title"] = Title,
        ["artist"] = Artist,
        ["album"] = Album,
        ["state"] = State,
        ["position_sec"] = PositionSec,
        ["duration_sec"] = DurationSec,
        ["current"] = Current,
    };
}

public sealed record MediaControlOutcome(
    bool Found, bool Accepted, MediaSessionInfo? Before, MediaSessionInfo? After,
    IReadOnlyList<string> Degraded, string? UnsupportedReason = null);

public interface IMediaSessions
{
    /// <summary>購読して保持している分をそのまま返す。命令のたびに問い合わせない。</summary>
    IReadOnlyList<MediaSessionInfo> Sessions();
    /// <summary>セッション管理自体が使えないときの理由。取れていないことを「鳴っていない」と混ぜないため。</summary>
    string? UnavailableReason { get; }
    Task<MediaControlOutcome> ControlAsync(string action, string? session,
        double? seekSec, double? deltaSec, CancellationToken token);
    /// <summary>メディアキー。トグルで逆に鳴り出す事故があるので、明示指定のときだけ呼ばれる。</summary>
    bool SendMediaKey(string action);
}

public sealed record VolumeState(int Volume, bool Muted, string? Device);

public interface IAudioVolume
{
    VolumeState Get();
    void SetVolume(int value);
    void SetMuted(bool muted);
}

public sealed record ForegroundInfo(
    string Title, string? Process, int Pid, long Hwnd, string? Monitor, WindowRect? Rect)
{
    public Dictionary<string, object?> ToJson() => new()
    {
        ["title"] = Title,
        ["process"] = Process,
        ["pid"] = Pid,
    };
}

public sealed record WindowInfo(string Title, string? Process, int Pid, string? Monitor, bool Foreground)
{
    public Dictionary<string, object?> ToJson() => new()
    {
        ["title"] = Title,
        ["process"] = Process,
        ["pid"] = Pid,
        ["monitor"] = Monitor,
        ["foreground"] = Foreground,
    };
}

/// <param name="Path">台帳に登録済みの実行ファイル／ショートカット（.lnk・.url）／フォルダ。</param>
/// <param name="New">既に窓が出ていても開き直す。既定は前面化だけ。</param>
public sealed record OpenAppRequest(
    string? Path, string? AppId, string? Label, string? Args, string? Process,
    WindowRect? MonitorRect, int WaitSec, string? WorkingDirectory = null, bool New = false,
    string? Uri = null, string? Query = null, string? TargetType = null);

/// <summary>
/// モニター1枚。Key はメインが "main"、それ以外は表示デバイスの
/// ハードウェア識別子（EDID 由来の DeviceID）から作る。デバイス名
/// （\\.\DISPLAY2）は抜き差しや順序で変わるので、台帳の呼び方が
/// 外れないようにキーには使わない。識別子が取れないときだけ
/// デバイス名に落とす。
/// </summary>
public sealed record MonitorInfo(
    string Key, string? Label, string Device, WindowRect Rect, WindowRect WorkArea,
    bool Primary, double? DpiScale = null)
{
    public Dictionary<string, object?> ToJson() => new()
    {
        ["key"] = Key, ["label"] = Label ?? Key, ["device"] = Device,
        ["rect"] = Rect.ToJson(), ["work_area"] = WorkArea.ToJson(),
        ["primary"] = Primary, ["dpi_scale"] = DpiScale,
    };
}

/// <summary>スタートメニューのショートカット1件。台帳への登録材料。</summary>
public sealed record InstalledApp(string Name, string Path, string? AppId = null)
{
    /// <summary>台帳の target の形。ショートカットは実体へ解決しない。</summary>
    public Dictionary<string, object?> TargetJson() => AppId is not null
        ? new() { ["type"] = "aumid", ["app_id"] = AppId }
        : new()
        {
            ["type"] = Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                       || Path.EndsWith(".url", StringComparison.OrdinalIgnoreCase)
                ? "shortcut" : "exe",
            ["path"] = Path,
        };

    public Dictionary<string, object?> ToJson() => new()
    {
        ["name"] = Name, ["label"] = Name, ["path"] = AppId is null ? Path : null,
        ["target"] = TargetJson(), ["process"] = null, ["aliases"] = new List<object?>(),
    };
}

public sealed record OpenUrlRequest(
    string Url, WindowRect? MonitorRect, string? BrowserPath, bool NewWindow, int WaitSec);

/// <summary>開く系の結果。撮影が要らない形で、何が開いたかを構造で返す。</summary>
public sealed record OpenOutcome(
    string? ErrorCode, string? ErrorMessage, Dictionary<string, object?> Data,
    IReadOnlyList<string> Degraded);

public interface IWindowOps
{
    ForegroundInfo Foreground();
    IReadOnlyList<WindowInfo> Windows();
    IReadOnlyList<InstalledApp> InstalledApps();
    IReadOnlyList<MonitorInfo> Monitors() => Array.Empty<MonitorInfo>();
    /// <summary>棚卸し用の音声デバイス名。名前だけ。</summary>
    (IReadOnlyList<string> Outputs, IReadOnlyList<string> Microphones) AudioDevices() =>
        (Array.Empty<string>(), Array.Empty<string>());
    Task<OpenOutcome> OpenAppAsync(OpenAppRequest request, CancellationToken token);
    Task<OpenOutcome> OpenUrlAsync(OpenUrlRequest request, CancellationToken token);
    OpenOutcome Focus(string? titleContains, int? pid);
    Task<OpenOutcome> CloseAsync(string? titleContains, int? pid, bool force, CancellationToken token);
}

/// <summary>
/// 通話を終わらせる口。統合側（窓）だけが持っている。
///
/// 終わらせるかどうかと、いつ終わらせるかの判断は持たない。叩かれたら
/// 今の通話を終わらせる、それだけだ。判断は通話の中の Muse がして、
/// 済んだら <c>call.end</c> を叩く（2026-12-22 作者の決定。アプリ側が
/// 動詞の結果と無音から「用事が済んだか」を推測する形は、経路のどこかで
/// 途切れると永遠に切れなかったので正本から外した）。
/// </summary>
public interface ICallControl
{
    /// <summary>今、終わらせられる通話があるか。</summary>
    bool CallActive { get; }

    /// <summary>今の通話を終わらせる。終わらせたら true。</summary>
    Task<bool> EndCallAsync();
}

public static class VerbJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);
}
