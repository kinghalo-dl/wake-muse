using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WakeMuse.BridgeEngine;
using WakeMuse.Core;
using WakeMuse.Native;

namespace WakeMuse.Services;

/// <summary>
/// PocketBase の中継キューから PC操作の命令を受ける。実証済みの
/// BridgeEngine（レーン別の並行、バックグラウンドジョブ、子プロセスの
/// 残存報告）をそのまま使い、このクラスは中継レコードとエンジンの間の
/// 翻訳に徹する。キューも「実行中」フラグも持たない。以前の単一キューでは、
/// 常駐を起こすシェルが出力パイプを掴むと撮影も入力も同じ門の後ろで全部
/// 止まった（2026-12-18 実機、約11時間）。
///
/// アプリ側で制約はかけない。期限・優先度・同時実行・排他は送る側が
/// レコードの options（JSON）でその都度指定し、本道の既定は全部無制限。
/// 承認も作業場所の範囲も無い。門はセッションのトグルだけで（PC操作の
/// オンオフはセッションに統合された）、閉じれば中継ごと止まる
/// （RelayProcessService 側）。制限はプロンプト側に置く。
///
/// 非常用（状態確認・緊急停止・ログ確認・再起動・ジョブ打ち切り）は別
/// コレクション muse_emergency、別の HttpClient、別のポーリングで受ける
/// （BridgeService.Emergency.cs）。画面の緊急停止ボタンも同じ処理を通る。
///
/// 管理者モードはレベル3の人がそのつどトグルで始める。アプリ自身を runas
/// で再起動し、終了はシェルのトークンで未昇格として再起動して戻る
/// （昇格プロセスからの通常起動では子が権限を継承してしまうため）。
/// サーバー側のフラグで自動実行を決める経路は作らない。
/// </summary>
public sealed partial class BridgeService : IDisposable
{
    const string AuthCollection = "muse_users";
    const string CommandsCollection = "muse_commands";
    const string SessionCollection = "muse_session";
    const string EmergencyCollection = "muse_emergency";
    const int PollIntervalMs = 1000;
    const int OutputHeadChars = 4000;
    const int OutputTailChars = 4000;
    static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);
    /// <summary>認証に失敗した後の休み。非常用の失敗時（3秒）と揃えてある</summary>
    static readonly TimeSpan AuthFailureCooldown = TimeSpan.FromSeconds(3);

    readonly SettingsStore _store;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly IUiThread _ui;
    readonly IUiTimer _timer;
    readonly List<MuseLogLine> _lines = new();
    readonly HashSet<string> _seenCommands = new(StringComparer.Ordinal);
    int _pulsing;
    bool _started, _disposed;
    MuseBridgeConfig? _config;
    string? _token, _sessionRecordId;
    DateTime _nextAuthAttemptUtc = DateTime.MinValue;
    Func<IntPtr>? _ownWindow;   // 自分の窓のハンドル。読むのは画面のスレッドだけ
    IntPtr _shellHandle;
    readonly object _seenLock = new(), _linesLock = new(), _errorLock = new();
    bool _startupSweepDone;
    readonly DateTime _bridgeStartedUtc = DateTime.UtcNow;
    bool _adminStopInitiated, _restartInProgress;
    RestartTarget _pendingRestart = RestartTarget.None;
    DateTime _lastHeartbeatUtc = DateTime.MinValue;
    bool _optionalFieldsUnsupported;
    readonly HashSet<string> _activeErrorKeys = new(StringComparer.Ordinal);
    string? _lastFailure;

    public BridgeService(SettingsStore store, IUiThread ui)
    {
        _store = store;
        _ui = ui;
        InputExecutor.Ui = ui;
        _engine = new BridgeEngine.BridgeEngine(new EngineOptions
        {
            // 緊急停止の書き戻しは非常用の接続を使う。本道の接続を借りると一緒に詰まる
            EmergencyRelay = new EmergencyRelayAdapter(this),
            // 「触ってよい範囲」。既定はオフで、設定の変更がその場で効く
            AccessPolicy = CurrentAccessPolicy,
        });
        // 拍の入口で裏へ移す。画面のタイマーから素直に始めると同期
        // コンテキストを掴んだままになり、JSON の解析、命令の取り込み、
        // 結果の書き戻し（投入の続きで始まる WatchCompletionAsync まで）
        // が全部 UI スレッドで続く。画面へ触る分は OnUi 経由に分かれて
        // いるので、裏で回しても表示の方は変わらない。拍そのものは1秒
        // のままなので、命令の遅れの約束も変わらない
        _timer = ui.CreateTimer(TimeSpan.FromMilliseconds(PollIntervalMs),
            () => _ = Task.Run(PulseAsync));
    }

    enum RestartTarget { None, ToElevated, ToNormal }
    AppSettings S => _store.Settings;
    public bool Connected { get; private set; }
    public string StatusText { get; private set; } = "";
    /// <summary>セッションが開いているか。旧い名前の互換で、実体は SessionOpen。</summary>
    public bool SessionActive => SessionOpen;
    public DateTime? SessionUntilUtc => null;

    /// <summary>
    /// セッション（2026-12-22 作者、同日に PC操作と統合）。制御は
    /// このトグル1つに統合され、開くと PC操作も有効になり中継も
    /// 動き、命令が通る。閉じると全部止まる。中継経由の命令は、
    /// セッションが開いている間だけ通る。期限は付けない（本人が
    /// 決めていない）。開閉はメインウィンドウのトグルが正本で、
    /// 設定のPC操作ページとトレイも同じ状態を見る。オンにする時
    /// だけ確認ダイアログを出すのは画面側の仕事。状態はプロセスの
    /// 中だけに持ち、再起動したら閉じた状態から始まる（保存されて
    /// いた PC操作のオンも起動時に落とす。Program 側）。
    /// </summary>
    public bool SessionOpen { get; private set; }
    public void SetSessionOpen(bool open)
    {
        if (SessionOpen == open) return;
        SessionOpen = open;
        Log.Write(open ? "session opened" : "session closed");
        RaiseUpdated();
    }
    public PermissionLevel EffectiveLevel => S.Level;
    public static bool Elevated => IsCurrentProcessElevated;
    /// <summary>起動引数 --admin-mode。昇格インスタンスだけが管理者モードの担い手になる。</summary>
    public bool StartInAdminMode { get; set; }

    /// <summary>
    /// 管理者モード中か。表示用の旗ではなく、「このプロセスが --admin-mode で
    /// 起動した昇格済みプロセスで、設定がレベル3で、停止処理中でない」こと
    /// そのものを見る。サーバーのフラグは見ない。
    /// </summary>
    public bool AdminMode => StartInAdminMode && IsCurrentProcessElevated
        && S.Level == PermissionLevel.Admin && !_adminStopInitiated;

    public static bool IsCurrentProcessElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    public bool Executing => Volatile.Read(ref _activeExecutions) > 0;

    /// <summary>
    /// ジョブが実行中か待機中か。下部に停止を出すかどうかの判定だけに使う。
    /// 短い動詞やシェルまで数えると、音量を聞くたびに赤い停止が瞬いて
    /// しまうので、ジョブとして登録された分に限る。緊急停止そのものは
    /// トレイの右クリックに常時ある。待機中も入れるのは、レーンの後ろで
    /// 詰まっている回こそ止めたくなるためだ。
    /// 投入・拾い上げ・完了のどれでも Updated が飛ぶので、表示側は
    /// ポーリングしなくてよい。
    /// </summary>
    public bool JobActive
    {
        get
        {
            var s = _engine.GetStatus();
            return s.Running.Any(r => r.IsJob) || s.Queued.Any(r => r.IsJob);
        }
    }
    public event Action? Updated;

    public void Start(Func<IntPtr>? ownWindow = null)
    {
        if (ownWindow is not null) _ownWindow = ownWindow;
        if (_disposed || _started) return;
        _started = true;
        TryLoadConfig();
        AttachVoiceRuntime();   // SMTC の購読と天気・音量の定期採取はここから温まる
        VoiceRuntime.ApplySettings(S);
        if (_ownWindow is not null) _shellHandle = _ownWindow();
        _timer.Start();
        _ = Task.Run(PulseAsync);   // タイマーの拍と同じく、入口で裏へ移す
        // 非常用は UI スレッドにも本道の拍にも乗せない。専用のループで回す
        _emergencyLoop = Task.Run(() => EmergencyLoopAsync(_emergencyCts.Token));
    }

    /// <summary>
    /// 設定の保存と PC操作トグルの切り替えから呼ばれる。接続先（URL・
    /// メール・パスワード）が前回と違うときだけトークンを捨てる。スライダー
    /// を1つ動かしただけの保存で本道と非常用の認証をやり直す理由は無いし、
    /// 中継を起こし直した回も PocketBase のトークンはそのまま通る
    /// （通らなければ 401 でその場で捨てて次の拍で認証し直す）。
    /// 認証失敗の休みは無条件に消す。設定を直して保存した回に、
    /// 休みの残りで待たされる形を避けるためだ
    /// </summary>
    public void ResetConnection()
    {
        _nextAuthAttemptUtc = DateTime.MinValue;
        var next = ConfigFromSettings();
        if (next != _config)
        {
            _config = next; _token = null; _emergencyToken = null; _sessionRecordId = null;
            _lastHeartbeatUtc = DateTime.MinValue;
        }
        VoiceRuntime.ApplySettings(S);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _emergencyCts.Cancel();
        _http.Dispose();
        _emergencyHttp.Dispose();
        // 実行中の仕事はここでは止めない。終了処理が勝手に決めることではない
    }

    bool TryLoadConfig()
    {
        if (_config is not null) return true;
        _config = ConfigFromSettings();
        return _config is not null;
    }

    /// <summary>今の設定が指す接続先。どれか欠けていれば null（未設定）</summary>
    MuseBridgeConfig? ConfigFromSettings()
    {
        var url = S.BridgeUrl.Trim().TrimEnd('/');
        var email = S.BridgeEmail.Trim();
        var password = _store.BridgePassword();
        return url.Length == 0 || email.Length == 0 || password.Length == 0
            ? null : new MuseBridgeConfig(url, email, password);
    }

    static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in root.EnumerateObject())
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        return null;
    }

    async Task PulseAsync()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _pulsing, 1, 0) != 0) return;
        try
        {
            if (!S.PcOn) { Connected = false; SetStatus(""); return; }
            if (_config is null && !TryLoadConfig()) { SetStatus("未設定"); return; }
            if (!await EnsureAuthAsync())
            {
                Connected = false;
                SetStatus("接続できません");
                NoteError("auth", "接続エラー: PocketBase の認証に失敗しました" + FailureSuffix());
                return;
            }
            if (!Connected) { Connected = true; SetStatus(""); }
            NoteRecovered("auth", "PocketBase の認証");
            // 窓のハンドルだけは UI スレッドの持ち物なので、取り直しは
            // OnUi へ投げる。窓が出た直後の1拍だけ古い（たいてい 0 の）
            // ままのことがあるが、撮影の "app" はプライマリへ落ちるだけだ
            if (_ownWindow is { } own)
                OnUi(() => { try { _shellHandle = own(); } catch { } });
            // 命令の取り込みは非常用の緊急停止と競合しないよう門を通す
            if (await _intakeGate.WaitAsync(0))
            {
                try
                {
                    await SweepOrphanedRecordsAsync();
                    await PollCommandsAsync();
                }
                finally { _intakeGate.Release(); }
            }
            await SendHeartbeatAsync();
        }
        catch { /* 通信の失敗は次の拍で回復を試す */ }
        finally { Interlocked.Exchange(ref _pulsing, 0); }
    }

    void OnUi(Action action)
    {
        if (_ui.IsCurrent) { action(); return; }
        _ui.Post(action);
    }
    void RaiseUpdated() => OnUi(() => Updated?.Invoke());
    void SetStatus(string text) => OnUi(() =>
    {
        if (string.Equals(StatusText, text, StringComparison.Ordinal)) return;
        StatusText = text; Updated?.Invoke();
    });
    void AddLine(string role, string text, string? summary = null)
    {
        // 命令の中身はファイルのログへ書かない（Issue に貼られる前提）。
        // 画面と非常用のログ確認が読むメモリ上の表にだけ残す。
        if (role == "error") Log.Write("bridge " + text);
        OnUi(() =>
        {
            lock (_linesLock)
            {
                _lines.Add(new MuseLogLine(role, text, summary));
                if (_lines.Count > 500) _lines.RemoveRange(0, _lines.Count - 500);
            }
            Updated?.Invoke();
        });
    }
    void NoteError(string key, string message)
    {
        lock (_errorLock) { if (!_activeErrorKeys.Add(key)) return; }
        AddLine("error", message);
    }
    void NoteRecovered(string key, string label)
    {
        lock (_errorLock) { if (!_activeErrorKeys.Remove(key)) return; }
        AddLine("error", $"接続が復旧しました: {label}");
    }
    bool TryMarkSeen(string id) { lock (_seenLock) return _seenCommands.Add(id); }
    bool IsSeen(string id) { lock (_seenLock) return _seenCommands.Contains(id); }
    string FailureSuffix() => _lastFailure is null ? "" : $" ({_lastFailure})";

    // ── PocketBase HTTP ──────────────────────────────────────────────────────
    async Task<JsonNode?> RequestAsync(HttpMethod method, string path, Dictionary<string, object?>? payload = null)
    {
        // 拍が裏で回るので、設定の保存（ResetConnection）と本当に並行する。
        // 接続先は1回の要求の間、控えた分だけを使う
        if (_config is not { } config) return null;
        try
        {
            using var req = new HttpRequestMessage(method, config.Url + path);
            if (_token is not null) req.Headers.TryAddWithoutValidation("Authorization", _token);
            if (payload is not null)
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _token = null; _lastFailure = null; return null; // 次の拍の再認証で回復する
            }
            if (!res.IsSuccessStatusCode)
            {
                _lastFailure = ((int)res.StatusCode).ToString(CultureInfo.InvariantCulture);
                return null;
            }
            _lastFailure = null;
            var text = await res.Content.ReadAsStringAsync();
            return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text);
        }
        catch (Exception ex) { _lastFailure = ex.GetType().Name; return null; }
    }

    async Task<JsonArray?> ListItemsAsync(string collection, string filter, string sort,
        int perPage = 50, bool reportError = true, int page = 1)
    {
        var path = $"/api/collections/{collection}/records?page={page}&perPage={perPage}"
                   + "&filter=" + Uri.EscapeDataString(filter)
                   + "&sort=" + Uri.EscapeDataString(sort);
        var node = await RequestAsync(HttpMethod.Get, path);
        var items = node?["items"] as JsonArray;
        if (items is null)
        {
            if (reportError && _lastFailure is not null)
                NoteError("list:" + collection, $"接続エラー: {collection} の取得に失敗しました{FailureSuffix()}");
            return null;
        }
        NoteRecovered("list:" + collection, collection);
        return items;
    }

    async Task<bool> EnsureAuthAsync()
    {
        if (_token is not null) return true;
        if (_config is not { } config) return false;
        // 認証の失敗だけ数秒休む。拍は1秒のまま回るが、パスワードが
        // 間違っている間ずっと毎秒 auth-with-password を叩くと、
        // PocketBase 側で bcrypt が毎回走る。非常用が失敗の拍を3秒に
        // 空けているのと同じ考えで、接続先を直した回は ResetConnection が
        // この休みを消すので、保存した瞬間に試し直せる
        if (DateTime.UtcNow < _nextAuthAttemptUtc) return false;
        var node = await RequestAsync(HttpMethod.Post,
            $"/api/collections/{AuthCollection}/auth-with-password",
            new Dictionary<string, object?> { ["identity"] = config.Email, ["password"] = config.Password });
        var token = node?["token"]?.GetValue<string>();
        if (string.IsNullOrEmpty(token))
        {
            // 休むのは PocketBase が返事をしたうえで弾いた回だけ
            // （_lastFailure が状態コードか、401/403 の null）。まだ
            // 起動していない・届かない回は bcrypt も走っていないので、
            // 1秒の拍のまま試して、起こし上がった瞬間に繋がる形を残す
            if (_lastFailure is null || _lastFailure.All(char.IsDigit))
                _nextAuthAttemptUtc = DateTime.UtcNow + AuthFailureCooldown;
            return false;
        }
        _token = token;
        return true;
    }

    static string? NodeString(JsonNode? node, string name) =>
        node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool NodeBool(JsonNode? node, string name)
    {
        var value = node?[name];
        if (value is null) return false;
        try { return value.GetValue<bool>(); } catch { return false; }
    }
    static DateTime? NodeDate(JsonNode? node, string name)
    {
        var raw = NodeString(node, name);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : null;
    }
    static string FormatPbDate(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    async Task<bool> EnsureSessionRecordAsync()
    {
        if (_sessionRecordId is not null) return true;
        if (!S.PcOn || (_config is null && !TryLoadConfig())) return false;
        if (!await EnsureAuthAsync()) return false;
        var items = await ListItemsAsync(SessionCollection, "", "-created", reportError: false);
        if (items is null) return false;
        if (items.Count > 0)
        {
            _sessionRecordId = NodeString(items[0], "id");
            return _sessionRecordId is not null;
        }
        var created = await RequestAsync(HttpMethod.Post,
            $"/api/collections/{SessionCollection}/records", HeartbeatPayload(optional: false));
        _sessionRecordId = NodeString(created, "id");
        return _sessionRecordId is not null;
    }

    Dictionary<string, object?> HeartbeatPayload(bool optional)
    {
        var payload = new Dictionary<string, object?>
        {
            ["heartbeat_at"] = FormatPbDate(DateTime.UtcNow),
            ["app_version"] = "wake-muse " + typeof(BridgeService).Assembly.GetName().Version?.ToString(3),
            ["permission_level"] = (int)S.Level,
        };
        if (optional)
        {
            // 前面の題名は「状態と一覧」の値。切ってある間は送らず、空を
            // 書いて中継に残っている古い題名も消す。印の項目は足さない。
            // 中継のスキーマに無い項目を送るとハートビートごと弾かれるためだ
            payload["fg_title"] = CurrentAccessPolicy().DisabledVerbCategories
                    .Contains(VerbCategories.Status)
                ? null
                : WindowProbe.TitleOf(WindowProbe.ForegroundHandle());
            payload["admin_mode"] = AdminMode;
            payload["pc_control"] = S.PcOn;
            payload["executing"] = Executing;
        }
        return payload;
    }

    async Task SendHeartbeatAsync()
    {
        if (DateTime.UtcNow - _lastHeartbeatUtc < HeartbeatInterval) return;
        if (!await EnsureSessionRecordAsync()) return;
        _lastHeartbeatUtc = DateTime.UtcNow;
        var res = await RequestAsync(HttpMethod.Patch,
            $"/api/collections/{SessionCollection}/records/{_sessionRecordId}",
            HeartbeatPayload(optional: !_optionalFieldsUnsupported));
        if (res is null && !_optionalFieldsUnsupported && _lastFailure == "400")
        {
            // admin_mode 等が無いスキーマでは、以後は基本分だけで送る
            _optionalFieldsUnsupported = true;
            await RequestAsync(HttpMethod.Patch,
                $"/api/collections/{SessionCollection}/records/{_sessionRecordId}",
                HeartbeatPayload(optional: false));
        }
        await RefreshVoiceContextIfScopeChangedAsync();
    }

    // ── 管理者モード ─────────────────────────────────────────────────────────
    /// <summary>表のトグルから。レベル3の人がそのつど始める。</summary>
    public void RequestAdminModeStart()
    {
        if (S.Level != PermissionLevel.Admin) return;
        if (AdminMode || _restartInProgress || _pendingRestart != RestartTarget.None) return;
        _adminStopInitiated = false;
        if (StartInAdminMode && IsCurrentProcessElevated) { RaiseUpdated(); return; }
        RequestRestart(RestartTarget.ToElevated);
    }

    /// <summary>
    /// 終了は通常権限で起動し直すところまで通す。昇格はプロセスのトークンに
    /// 付いているので、旗を落とすだけではこのプロセスの権限は落ちない。
    /// 走っている仕事は止めてから再起動する（切替を押したら仕事は止まる）。
    /// </summary>
    public void RequestAdminModeStop()
    {
        if (!AdminMode && !StartInAdminMode && !IsCurrentProcessElevated) return;
        if (_restartInProgress || _pendingRestart != RestartTarget.None) return;
        _adminStopInitiated = true;
        AddLine("result", "管理者モードを終了します。通常権限で再起動します。", "管理者モード終了");
        RaiseUpdated();
        RequestRestart(RestartTarget.ToNormal);
    }

    void RequestRestart(RestartTarget target)
    {
        if (!TryLatchRestart(target)) return;
        _ = Task.Run(async () =>
        {
            var report = await RestartCoreAsync(target);
            if (report.RestartInvoked) ScheduleShutdown();
            else _adminStopInitiated = false;
        });
    }
    bool TryLatchRestart(RestartTarget target)
    {
        if (_restartInProgress || _pendingRestart != RestartTarget.None) return false;
        _restartInProgress = true; _pendingRestart = target; return true;
    }
    void ReleaseRestartLatch(RestartTarget target)
    {
        _restartInProgress = false; _pendingRestart = RestartTarget.None;
    }

    /// <summary>実行中の仕事を落としてから後継を起動する。終了は呼び出し側が行う。</summary>
    async Task<RestartReport> RestartCoreAsync(RestartTarget target, RestartOptions? options = null)
    {
        var report = await _engine.RestartAsync(
            () => { LaunchSuccessor(target); return Task.CompletedTask; }, options);
        if (!report.RestartInvoked)
        {
            ReleaseRestartLatch(target);
            AddLine("error", "再起動に失敗しました: " + (report.Error ?? "理由不明"));
            RaiseUpdated();
            return report;
        }
        _pendingRestart = RestartTarget.None;
        if (!report.Stop.Folded)
            AddLine("error", "畳めない実行を残したまま再起動します。" + report.Stop.Summary());
        return report;
    }

    void LaunchSuccessor(RestartTarget target)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            throw new InvalidOperationException("自分の実行ファイルの場所が分かりません");
        var launched = false;
        if (target == RestartTarget.ToNormal && IsCurrentProcessElevated)
        {
            // 昇格プロセスから Process.Start すると子がトークンを継承し、
            // 「通常権限で再起動」したつもりでも後継が昇格したままになる。
            // シェルのトークンで未昇格として起動し、失敗したら権限を
            // 引き継ぐ方式へは落とさない
            launched = UnelevatedLauncher.TryLaunch(exe, "--normal-mode", out var launchError);
            if (!launched)
                throw new InvalidOperationException(
                    "通常権限の後継を起動できませんでした。昇格したままの再起動はしません: " + launchError);
        }
        if (!launched)
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
            if (target == RestartTarget.ToElevated)
            {
                psi.Verb = "runas";
                psi.ArgumentList.Add("--admin-mode");
            }
            else psi.ArgumentList.Add("--normal-mode");
            Process.Start(psi);
        }
    }

    void ScheduleShutdown()
    {
        _ui.Quit();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8));
            Environment.Exit(0);
        });
    }

    // ── コマンド受信 ─────────────────────────────────────────────────────────
    async Task PollCommandsAsync()
    {
        if (_restartInProgress || _adminStopInitiated || _pendingRestart != RestartTarget.None) return;
        for (var page = 1; page <= 20; page++)
        {
            var items = await ListItemsAsync(CommandsCollection, "status = \"pending\"", "created", page: page);
            if (items is null) return;
            foreach (var item in items)
            {
                var id = NodeString(item, "id");
                if (id is null || !TryMarkSeen(id)) continue;
                var kind = (NodeString(item, "kind") ?? "").Trim().ToLowerInvariant();
                if (kind.Length == 0) kind = "shell";
                Ingest(new MuseCommand(id, NodeString(item, "command") ?? "", NodeString(item, "cwd"),
                    NodeBool(item, "elevate"), NodeString(item, "purpose"),
                    NodeDate(item, "created") ?? DateTime.UtcNow, kind,
                    NodeString(item, "payload"), NodeString(item, "attachment"), NodeString(item, "options")));
            }
            if (items.Count < 50) return;
        }
    }

    void Ingest(MuseCommand cmd)
    {
        var options = BridgeCommandOptions.ParseWithPayloadMeta(cmd.OptionsJson, cmd.Payload);
        if (options.Error is not null) { FinishWithoutRunning(cmd, "failed", options.Error); return; }
        if (PermissionGate.Check(cmd.Kind, cmd.Elevate, AdminMode) is { } denied)
        {
            FinishWithoutRunning(cmd, cmd.Elevate ? "blocked" : "failed", denied);
            return;
        }
        if (!SessionOpen)
        {
            FinishWithoutRunning(cmd, "blocked",
                "セッションが開いていません。メインウィンドウのトグルで開いてから送り直してください");
            return;
        }
        if (options.ValidFor is { } validFor && DateTime.UtcNow - cmd.CreatedUtc > validFor)
        {
            FinishWithoutRunning(cmd, "expired",
                $"送る側が付けた有効期限（{Describe(validFor)}）を過ぎていたため実行しませんでした");
            return;
        }
        SubmitToEngine(cmd, options);
    }

    void FinishWithoutRunning(MuseCommand cmd, string status, string reason)
    {
        _ = WriteRecordGatedAsync(cmd.Id, () => RequestAsync(HttpMethod.Patch,
            $"/api/collections/{CommandsCollection}/records/{cmd.Id}",
            new Dictionary<string, object?> { ["status"] = status, ["stderr"] = reason, ["exit_code"] = -1 }));
        AddLine("result", reason, $"{StatusLabel(status)}  " + FirstLine(DescribeCommand(cmd)));
    }

    static string StatusLabel(string status) => status switch
    {
        "done" => "完了", "blocked" => "ブロック", "expired" => "失効", "denied" => "拒否",
        "discarded" => "破棄", "cancelled" => "打ち切り", "timed_out" => "期限切れ",
        "queue_timed_out" => "待機期限切れ", "emergency_stopped" => "緊急停止",
        "interrupted" => "中断", _ => "失敗",
    };
    static string Describe(TimeSpan span) => span.TotalSeconds switch
    {
        < 90 => $"{span.TotalSeconds:0.#}秒",
        < 5400 => $"{span.TotalMinutes:0.#}分",
        _ => $"{span.TotalHours:0.#}時間",
    };

    /// <summary>
    /// 起動直後に1回だけ、前任が残した running / queued を interrupted にする。
    /// 勝手に走らせ直すことはしない。送り直すかどうかは送る側が決める。
    /// </summary>
    async Task SweepOrphanedRecordsAsync()
    {
        if (_startupSweepDone) return;
        for (var page = 0; page < 10; page++)
        {
            var items = await ListItemsAsync(CommandsCollection,
                "status = \"running\" || status = \"queued\"", "created", reportError: false);
            if (items is null) return;
            _startupSweepDone = true;
            if (items.Count == 0) return;
            var swept = 0;
            foreach (var item in items)
            {
                var id = NodeString(item, "id");
                if (id is null || IsSeen(id)) continue;
                var res = await RequestAsync(HttpMethod.Patch,
                    $"/api/collections/{CommandsCollection}/records/{id}",
                    new Dictionary<string, object?>
                    {
                        ["status"] = "interrupted",
                        ["stderr"] = "アプリが再起動したため、この命令の実行は途中で終わりました。"
                                     + "どこまで進んだかはこちらでは分かりません。必要なら送り直してください",
                        ["exit_code"] = -1,
                    });
                if (res is not null) swept++;
            }
            if (swept == 0 || items.Count < 50) return;
        }
    }

    static string DescribeCommand(MuseCommand cmd)
    {
        var what = cmd.Kind switch
        {
            "capture" => "画面キャプチャ",
            "input" => "入力操作",
            "uia" => "UI要素の取得",
            "file" => "ファイル配送",
            "verb" => "音声動詞 " + (cmd.Purpose ?? ""),
            _ => cmd.Purpose is { Length: > 0 } p ? p : "シェル",
        };
        return BridgeCommandOptions.Parse(cmd.OptionsJson).Job ? "[ジョブ] " + what : what;
    }

    static int GetInt(JsonElement root, string name, int fallback)
    {
        if (root.ValueKind != JsonValueKind.Object) return fallback;
        foreach (var prop in root.EnumerateObject())
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out var value))
                return value;
        return fallback;
    }

    // capture の payload。target は all / primary / monitor / rect が正本で
    // （docs/verb-interface.md）、monitor にはキー（"main" や status の
    // monitors[].key）かデバイス名か番号を渡す。"work" は廃止した。
    // アプリは作業場所を知らず、矩形は Muse が台帳から解決して渡す。
    // 旧い道具が送る work / app / launcher / main / monitor:N は、
    // アプリのあるモニター・プライマリ等へ黙って落とす互換だけ残す。
    (string Target, Rectangle? Rect, int MaxWidth, string? Format) ParseCaptureRequest(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return ("primary", null, 0, null);
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var target = GetString(root, "target")?.Trim().ToLowerInvariant() ?? "primary";
            var maxWidth = Math.Max(0, GetInt(root, "maxWidth", GetInt(root, "max_width", 0)));
            var format = GetString(root, "format")?.Trim().ToLowerInvariant();
            if (format is not ("png" or "jpeg" or "jpg")) format = null;
            if (target == "rect")
            {
                var w = GetInt(root, "w", GetInt(root, "width", 0));
                var h = GetInt(root, "h", GetInt(root, "height", 0));
                return w > 0 && h > 0
                    ? ("rect", new Rectangle(GetInt(root, "x", 0), GetInt(root, "y", 0), w, h), maxWidth, format)
                    : ("primary", null, maxWidth, format);
            }
            if (target == "monitor")
            {
                var key = GetString(root, "monitor")?.Trim();
                if (string.IsNullOrEmpty(key) || key == "main") return ("primary", null, maxWidth, format);
                var monitor = VoiceRuntime.Services.Monitors()
                    .FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.Device, key, StringComparison.OrdinalIgnoreCase));
                if (monitor is not null)
                    return ("rect", new Rectangle(monitor.Rect.X, monitor.Rect.Y,
                        monitor.Rect.Width, monitor.Rect.Height), maxWidth, format);
                return int.TryParse(key, out var n)
                    ? ($"monitor:{n}", null, maxWidth, format) : ("primary", null, maxWidth, format);
            }
            if (target is "all" || target.StartsWith("monitor:", StringComparison.Ordinal))
                return (target, null, maxWidth, format);
            if (target is "primary" or "main") return ("primary", null, maxWidth, format);
            if (target is "app" or "launcher" or "work") return ("app", null, maxWidth, format);
            return ("primary", null, maxWidth, format);
        }
        catch { return ("primary", null, 0, null); }
    }

    static string Truncate(string text)
    {
        if (text.Length <= OutputHeadChars + OutputTailChars) return text;
        var omitted = text.Length - OutputHeadChars - OutputTailChars;
        return text[..OutputHeadChars] + $"\n...（{omitted} 文字を省略）...\n" + text[^OutputTailChars..];
    }
    static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..60] + "…";
    }
    sealed record MuseBridgeConfig(string Url, string Email, string Password);
}

public sealed record MuseLogLine(string Role, string Text, string? Summary = null);

/// <summary>
/// 中継の muse_commands レコード1件。実行の指定（期限・優先度・レーン・
/// ジョブ等）は Payload に混ぜず OptionsJson（options）へ分けてある。
/// </summary>
public sealed record MuseCommand(
    string Id, string Command, string? Cwd, bool Elevate, string? Purpose,
    DateTime CreatedUtc, string Kind = "shell", string? Payload = null,
    string? Attachment = null, string? OptionsJson = null);
