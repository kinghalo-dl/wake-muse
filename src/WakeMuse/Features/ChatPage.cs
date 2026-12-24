using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using WakeMuse.Core;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 左のチャットのページ。読み込みの失敗と白画面の手当て、題名の読み取り、
/// 公式の電話ボタンの出し入れを持つ。表示する枠（WebView2 の部品、
/// 大きさ、下地の色）は窓の物で、ここへは中身（CoreWebView2）だけが渡る。
/// </summary>
internal sealed class ChatPage(FeatureContext f)
{
    CoreWebView2? _core;
    Func<double> _zoom = () => 1;

    public bool Ready => _core is not null;
    public CoreWebView2? Core => _core;
    public string Url => _core?.Source ?? "";
    /// <summary>ページが描けて落ち着いているか（AppState.ChatSettled）。</summary>
    public bool Settled { get; private set; }

    /// <summary>読み込みが失敗で返った。こちらが起こした遷移かどうかは受け手が決める。</summary>
    public event Action? NavigationFailed;

    readonly WebReloadPolicy _webReload = new();
    IUiTimer? _webReloadTimer;
    // 200 で返ったのに描けていない白画面は、遷移の失敗とは別に数える
    // （BlankPagePolicy）。世代は、行き先が変わった後に前のページの
    // 判定や読み直しが今のページへ当たらないための印だ
    readonly BlankPagePolicy _blankPage = new();
    IUiTimer? _blankTimer;
    int _blankGeneration;
    // 自動の Reload を出した時刻。次に来る NavigationKind.Reload が
    // 自分のものか、手で押した F5 かを見分けるためだけに持つ
    DateTime? _autoReloadAt;
    int _settleGeneration;
    IUiTimer? _settleFallback;
    // 返事を待つ見張り（SlowResponsePolicy）。番号は遷移ごとに変わるので、
    // 自分で見切った遷移の「中止」を読み込みの失敗と数えないために持つ
    readonly SlowResponsePolicy _slow = new();
    IUiTimer? _slowTimer;
    ulong _pendingNav, _abandonedNav, _browserNav;
    long _navStartedAt;

    /// <summary>窓が枠を作り終えたところで渡す。ここから先の中身の面倒はこちらが見る。</summary>
    public void Attach(CoreWebView2 core, Func<double> zoom)
    {
        _zoom = zoom;
        PageSetup.Apply(core);
        core.NavigationCompleted += (_, e) =>
        {
            if (e.NavigationId == _browserNav) return;   // ブラウザへ渡して止めた分
            if (e.NavigationId == _pendingNav) _slowTimer?.Stop();
            if (e.NavigationId == _abandonedNav && !e.IsSuccess) return;   // 自分で見切った分
            OnNavigationCompleted(e.IsSuccess, e.WebErrorStatus.ToString(),
                e.HttpStatusCode, core.Source);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (e.Cancel) { _browserNav = e.NavigationId; return; }
            OnNavigationStarting(e.NavigationKind);
            WatchResponse(e.NavigationId, e.Uri, e.IsRedirected);
        };
        core.ContentLoading += (_, e) =>
        {
            if (e.NavigationId != _pendingNav) return;
            _slowTimer?.Stop();
            Log.Write($"web response ms={Environment.TickCount64 - _navStartedAt} errorPage={e.IsErrorPage}");
        };
        // 読み込みの完了は画像なども待つ。描けたかは文書ができた所から見る
        core.DOMContentLoaded += (_, _) =>
        {
            _ = core.ExecuteScriptAsync(LoadMeter.PageJs);
            _ = WatchSettledAsync();
        };
        _core = core;
        _ = f.Meter.RunAsync("startup", 30);
    }

    /// <summary>返事が来ないまま置かれた読み込みを、1回だけ出し直す。</summary>
    void WatchResponse(ulong id, string url, bool redirected)
    {
        _slowTimer?.Stop();
        if (!redirected) _navStartedAt = Environment.TickCount64;
        _pendingNav = id;
        if (!_slow.ShouldWatch(url, redirected)) return;
        _slowTimer = f.Ui.CreateTimer(TimeSpan.FromMilliseconds(SlowResponsePolicy.WaitMs), () =>
        {
            _slowTimer?.Stop();
            if (id != _pendingNav || !_slow.Take()) return;
            Log.Write($"web response slow: retry once after {SlowResponsePolicy.WaitMs}ms "
                    + $"url={WebReloadPolicy.RedactUrl(url)}");
            // Reload は今出ている文書を読み直すので、行き先を指定して出し直す
            _abandonedNav = id;
            try { _core!.Navigate(url); }
            catch (Exception ex) { _abandonedNav = 0; Log.Write("web response retry failed " + ex.Message); }
        });
        _slowTimer.Start();
    }

    void SetSettled(bool on, bool content = false)
    {
        if (Settled == on) return;
        Settled = on;
        if (on) _settleFallback?.Stop();
        f.Raise(AppPart.ChatPage);
        // 右の待機を解くのは「本当に描けた」回だけ。時間切れで
        // 落ち着いたことにした回は帯の同期のためで、左がまだ
        // 読み込み中なのに右のページ読み込みまで重ねると、混んだ
        // 回線で互いに遅くする（2026-12-24 実機）。右は上限の
        // 20秒でどのみち用意される
        if (on && content) f.Standby.OnLeftSettled();
    }

    /// <summary>
    /// 描けたかを軽い探査で見て、落ち着いた合図を1回だけ出す。隠れた
    /// 窓では描画の合図（rAF）が来ないので、入力欄が在ればよしとする。
    /// 入力欄の無いページ（ログイン画面など）は時間で落ち着いたとみなす。
    /// </summary>
    async Task WatchSettledAsync()
    {
        if (Settled) return;
        var gen = ++_settleGeneration;
        var t0 = Environment.TickCount64;
        var content = false;
        while (true)
        {
            var probe = await f.Parking.ProbeAsync();
            if (gen != _settleGeneration) return;   // 次の遷移か失敗が来た
            var drawn = probe is { Composer: true } p && (p.Painted || f.Window.Hidden);
            if (drawn || Environment.TickCount64 - t0 > 6000) { content = drawn; break; }
            await Task.Delay(120);
            if (gen != _settleGeneration) return;
        }
        SetSettled(true, content);
    }

    public void GoHome() => _core?.Navigate(f.Defs.HomeUrl);

    /// <summary>
    /// 手で押す読み直し（タイトル帯右のボタン）。エラー画面で
    /// 止まった回は自動の手当てが届かないことがある（2026-12-24
    /// 実機: 応答8秒の後に Timed out の画面で静止し、遷移の失敗にも
    /// 白画面にも数えられなかった）。自動で繰り返す形にはせず、
    /// 押したときだけ左のページを読み直す。手動の数え直しは
    /// OnNavigationStarting が Reload の種類で見て行う。
    /// </summary>
    public void ReloadPage()
    {
        if (!Ready) return;
        try { _core!.Reload(); }
        catch (Exception ex) { Log.Write("manual reload failed " + ex.Message); }
    }

    /// <summary>枠の用意を待つ。声の経路が起動直後に来た回のため。</summary>
    public async Task<bool> WaitReadyAsync(int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (Ready) return true;
            await Task.Delay(100).ConfigureAwait(true);
        }
        return Ready;
    }

    /// <summary>
    /// 読み込み失敗を HTTP ステータス付きで記録し、一過性のものだけ
    /// 回数上限つきで読み直す。実機では起動直後の初回だけが timed out の
    /// 白画面になり、手で再読み込みすると戻った（2026-12-19）。
    /// 同じ WebView2 の Reload なので、ユーザーデータもログインも残る。
    /// ここは左のチャットだけの話だ。通話は右のページの中にあるので、
    /// 通話中に左を読み直しても音声接続には触れない。
    /// </summary>
    void OnNavigationCompleted(bool success, string error, int http, string url)
    {
        if (!success) NavigationFailed?.Invoke();
        if (success)
        {
            _webReload.Reset();
            _webReloadTimer?.Stop();
            _slow.OnSuccess();
            // 履歴から戻った文書では DOMContentLoaded が来ない回がある
            _ = WatchSettledAsync();
            ScheduleBlankCheck();
            f.Window.ScheduleFrameCapture("nav");
            return;
        }
        _blankGeneration++; _blankTimer?.Stop();
        _settleGeneration++; SetSettled(false);
        var busy = f.CallBusy;
        var delay = _webReload.OnFailure(http, callBusy: false);
        Log.Write($"web navigation failed error={error} http={http} url={WebReloadPolicy.RedactUrl(url)} "
                + $"callBusy={busy} attempt={_webReload.Attempts}/{WebReloadPolicy.MaxAttempts} "
                + (delay is null ? "no auto reload" : $"auto reload in {delay.Value.TotalSeconds:0}s"));
        if (delay is null) return;
        _webReloadTimer?.Stop();
        _webReloadTimer = f.Ui.CreateTimer(delay.Value, () =>
        {
            _webReloadTimer?.Stop();
            if (!Ready) return;
            try { _autoReloadAt = DateTime.UtcNow; _core!.Reload(); }
            catch (Exception ex)
            { _autoReloadAt = null; Log.Write("web auto reload failed " + ex.Message); }
        });
        _webReloadTimer.Start();
    }

    /// <summary>
    /// 遷移は成功したのに中身が描けていない白画面の判定。遷移完了から
    /// 描けるはずの時間（8秒）を過ぎて1回だけページへ聞く。聞くたびに
    /// 白いと数える形にはしない。遅い回線の正常な読み込みを白画面に
    /// してしまうためだ（BlankPagePolicy の注記）。
    ///
    /// 隠れている間と通話中は聞かずに先へ延ばす。隠れた WebView2 では
    /// 入力欄が見えていない扱いになる回があり（2026-12-22 実機）、
    /// 通話は右で成立しているので左を読み直す理由が無い。延ばすのは
    /// タイマーだけで、ページへ聞くのは最後の1回だけだ。
    ///
    /// 白いと決めるのは「入力欄が無く、文字もほぼ無い」回だけにする。
    /// ログイン画面やエラーの案内は入力欄が無くても文字があるので、
    /// そちらを読み直し続ける形にはならない。聞くのは件数だけで、
    /// 本文は受け取らない。
    /// </summary>
    void ScheduleBlankCheck()
    {
        var gen = ++_blankGeneration;
        ArmBlankTimer(gen, TimeSpan.FromSeconds(8), () => _ = CheckBlankAsync(gen));
    }

    void ArmBlankTimer(int gen, TimeSpan delay, Action fire)
    {
        _blankTimer?.Stop();
        _blankTimer = f.Ui.CreateTimer(delay, () =>
        {
            _blankTimer?.Stop();
            if (gen == _blankGeneration) fire();
        });
        _blankTimer.Start();
    }

    async Task CheckBlankAsync(int gen)
    {
        if (gen != _blankGeneration || !Ready) return;
        if (f.Window.Hidden || f.CallBusy)
        {
            ArmBlankTimer(gen, TimeSpan.FromSeconds(5), () => _ = CheckBlankAsync(gen));
            return;
        }
        bool composer; int text, els; string ready;
        try
        {
            var raw = await _core!.ExecuteScriptAsync("""
                (() => {
                  const c = document.querySelector(
                    'textarea,[contenteditable="true"],[role="textbox"]');
                  const r = c ? c.getBoundingClientRect() : null;
                  return JSON.stringify({
                    composer: !!(r && r.width > 40 && r.height > 10),
                    text: (document.body?.innerText || '').replace(/\s+/g, '').length,
                    els: document.body ? document.body.querySelectorAll('*').length : 0,
                    ready: document.readyState });
                })()
                """);
            using var d = JsonDocument.Parse(JsonSerializer.Deserialize<string>(raw) ?? "{}");
            var root = d.RootElement;
            composer = root.TryGetProperty("composer", out var c)
                && c.ValueKind == JsonValueKind.True;
            text = root.TryGetProperty("text", out var t) ? t.GetInt32() : 0;
            els = root.TryGetProperty("els", out var e) ? e.GetInt32() : 0;
            ready = root.TryGetProperty("ready", out var rd) ? rd.GetString() ?? "" : "";
        }
        catch (Exception ex)
        {
            // 聞けなかった回は白いと数えない。遷移の途中やレンダラ側の
            // 事故（台帳#20）を、白画面の読み直しで手当てしたことにしない
            Log.Write("blank check could not ask: " + ex.Message);
            return;
        }
        if (gen != _blankGeneration) return;   // 聞いている間に行き先が変わった
        if (composer || text >= 30)
        {
            if (_blankPage.Attempts > 0 || _blankPage.GaveUp)
                Log.Write($"blank page recovered composer={composer} text={text} els={els}");
            _blankPage.OnContentConfirmed();
            if (f.VoiceStatus == "ページが描けませんでした") f.SetVoiceStatus("");
            return;
        }
        var delay = _blankPage.OnBlank(f.CallBusy);
        Log.Write($"blank page text={text} els={els} ready={ready} "
                + $"attempt={_blankPage.Attempts}/{BlankPagePolicy.MaxAttempts} "
                + (delay is null ? _blankPage.GaveUp ? "gave up" : "call busy, not counted"
                                 : $"auto reload in {delay.Value.TotalSeconds:0}s"));
        StateLog.Note("nav", _blankPage.GaveUp ? "blank-gave-up" : "blank",
            $"attempt={_blankPage.Attempts} text={text} els={els}");
        if (delay is null)
        {
            if (_blankPage.GaveUp) f.SetVoiceStatus("ページが描けませんでした");
            return;
        }
        ArmBlankTimer(gen, delay.Value, () =>
        {
            if (!Ready || f.CallBusy) return;
            try { _autoReloadAt = DateTime.UtcNow; _core!.Reload(); }
            catch (Exception ex)
            { _autoReloadAt = null; Log.Write("blank page auto reload failed " + ex.Message); }
        });
    }

    /// <summary>
    /// 手で読み直したら（F5・Ctrl+R。読み直しのボタンは置いていない）、
    /// 自動の回数は数え直す。自分の自動 Reload も同じ種類で来るので、
    /// 出した直後の1回だけは自分のものとして数え直さない。時刻で見るのは、
    /// Reload が遷移を起こさなかった回に印が残り、次の手動まで
    /// 自分のものと誤認しないため。
    /// どの遷移でも、待ち中の自動読み直しは捨てる。行き先が変わった後に
    /// 前のページの失敗で読み直すと、今開いているページを潰す。
    /// </summary>
    void OnNavigationStarting(CoreWebView2NavigationKind kind)
    {
        _webReloadTimer?.Stop();
        _blankGeneration++; _blankTimer?.Stop();
        _settleGeneration++; SetSettled(false);
        // 遷移が始まったまま完了の合図が来ない回（ダウンロードなど）で、
        // バーの同期が止まったままにならないための保険
        _settleFallback ??= f.Ui.CreateTimer(TimeSpan.FromSeconds(30), () =>
        { _settleFallback?.Stop(); _ = WatchSettledAsync(); });
        _settleFallback.Stop(); _settleFallback.Start();
        if (kind != CoreWebView2NavigationKind.Reload) return;
        var mine = _autoReloadAt is { } at && DateTime.UtcNow - at < TimeSpan.FromSeconds(5);
        _autoReloadAt = null;
        if (!mine) { _webReload.Reset(); _blankPage.OnManualReload(); }
    }

    /// <summary>
    /// 今描けている画面から、指定IDのチャットの名前を取る。遷移はしない。
    /// サイドバーの行にIDが無い作りなので（2026-12-20 実機のDOM）、名前が
    /// 取れるのは今いるURLがそのチャットの回だけだ。別の画面にいれば
    /// 空を返す。そのチャットを開いて設定を開き直すか、設定し直せば入る。
    /// </summary>
    public async Task<string> TitleOfAsync(string chatId)
    {
        if (!Ready || chatId.Trim().Length == 0) return "";
        try
        {
            var script = "(() => { const P = "
                + JsonSerializer.Serialize(new { chatId = chatId.Trim() })
                + "; const D = " + f.Defs.Json + ";\n"
                + CallScript.TitleJs + "\n})()";
            var raw = await _core!.ExecuteScriptAsync(script);
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            if (inner.Length == 0) return "";
            var candidates = JsonSerializer.Deserialize<List<string?>>(inner) ?? new();
            return CallChatText.PickTitle(candidates);
        }
        catch (Exception ex)
        {
            Log.Write("call chat title: " + ex.Message);
            return "";
        }
    }

    /// <summary>
    /// 左のチャットの公式電話ボタン。通話の間だけ隠す。左を見てる
    /// つもりで触ると通話が切れるためで、普段のチャットでは公式の
    /// まま出す。失敗してもチャット自体は壊れない。
    /// </summary>
    /// <summary>通話開始の直前に、左ページの電話ボタン探索を記録する。探索は変えない。</summary>
    public async Task<string> PhoneSearchJsonAsync()
    {
        if (!Ready) return "";
        try
        {
            var raw = await _core!.ExecuteScriptAsync(
                CallScript.Build(f.Defs.Json, "phone-log", _zoom(), muted: false, guard: false, chatId: ""));
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch (Exception ex)
        {
            Log.Write("chat phone search: " + ex.Message);
            return "";
        }
    }

    public async Task ShowPhoneAsync(bool hide)
    {
        if (!Ready) return;
        try
        {
            var raw = await _core!.ExecuteScriptAsync(
                CallScript.Build(f.Defs.Json, hide ? "hide-phone" : "show-phone", _zoom(),
                    muted: false, guard: false, chatId: ""));
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            if (inner.Length > 0)
            {
                using var d = JsonDocument.Parse(inner);
                if (d.RootElement.TryGetProperty("diag", out var v))
                    Log.Write("chat " + (v.GetString() ?? ""));
            }
        }
        catch (Exception ex) { Log.Write("chat phone: " + ex.Message); }
    }
}

/// <summary>左右のページに共通の下ごしらえ。</summary>
internal static class PageSetup
{
    public static void Apply(CoreWebView2 core)
    {
        core.Settings.IsStatusBarEnabled = false;
        core.PermissionRequested += (_, e) =>
        {
            e.State = ChatUrl.IsMuseUrl(e.Uri)
                && e.PermissionKind is CoreWebView2PermissionKind.Microphone
                    or CoreWebView2PermissionKind.Camera
                ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Default;
        };
        // 外のサイトは既定のブラウザへ渡す。渡せなかった回だけ中で開く
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!ChatUrl.OpensInBrowser(e.Uri, core.Source, newWindow: true, redirected: false)
                || !BrowserLauncher.TryOpen(e.Uri)) core.Navigate(e.Uri);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (e.IsUserInitiated
                && ChatUrl.OpensInBrowser(e.Uri, core.Source, newWindow: false, e.IsRedirected)
                && BrowserLauncher.TryOpen(e.Uri)) e.Cancel = true;
        };
    }
}
