using System.Diagnostics;
using System.Text.Json;

namespace WakeMuse.VoiceVerbs;

/// <summary>
/// 動詞が触る部品一式。統合側が組み立てて渡す。
/// <paramref name="VoiceDataDirectory"/> は天気キャッシュや温める先と同じ
/// voice フォルダで、voice.wait が endpointing.json を書く場所になる。
/// </summary>
public sealed record VerbServices(
    IMediaSessions Media,
    IAudioVolume Volume,
    IWindowOps Windows,
    ContextSnapshotService Snapshot,
    WeatherCache Weather,
    MediaWarmer Warmer,
    string VoiceDataDirectory,
    ICallControl? Call = null);

/// <summary>
/// kind="verb" の payload を動詞へ振り分ける。
///
/// payload は {"verb": "...", "args": {...}, "id": "任意の相関ID"} か、
/// ルーチンの {"steps": [{"verb":..., "args":...}, ...]}。ルーチンの名前や
/// 中身は台帳にしか無いので、アプリが受けるのは steps の配列だけだ。
/// 1手が失敗しても残りは進み、結果は手ごとに返す。「配信準備」の3手目が
/// 転んでも1手目と2手目が無かったことにはならない。
///
/// 保存の口（shortcut.save 等）と既定値の口はここに入れない。台帳は
/// 手元のもので、往復も要らないためだ。voice.wait が例外なのは、倍率を
/// 決めるのは台帳でも、無音判定が読むファイルは PC にしか無いからになる。
/// 生のシェルは逃げ道として既存の kind="shell" に残るが、手元の do.py は
/// 声の命令ではシェルを使わない決まりなので、待ちの置き場は動詞で持つ。
/// </summary>
public sealed class VerbDispatcher
{
    public static readonly IReadOnlySet<string> KnownVerbs = new HashSet<string>(StringComparer.Ordinal)
    {
        "media.resume", "media.play", "media.pause", "media.stop", "media.next", "media.prev",
        "media.now", "media.seek",
        "volume.get", "volume.set", "volume.up", "volume.down", "volume.mute",
        "app.open", "url.open", "window.focus", "window.close", "window.list",
        "app.list",
        "status", "weather", "warm.set", "warm.status", "warm.now",
        "inventory.collect", "memo.add", "voice.wait", "voice.sensitivity",
        "call.end",
    };

    readonly VerbServices _services;

    public VerbDispatcher(VerbServices services) => _services = services;

    /// <summary>
    /// payload の動詞名だけを読む。音声ウィンドウのレベル判定が、実行の前に
    /// 中身へ触らずに決めるためのもの。読めなければ false。
    /// </summary>
    public static bool TryReadVerbs(string? payload, out IReadOnlyList<string> verbs)
    {
        verbs = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(payload)) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var step in steps.EnumerateArray())
                {
                    if (step.ValueKind != JsonValueKind.Object
                        || !step.TryGetProperty("verb", out var name)
                        || name.ValueKind != JsonValueKind.String) return false;
                    list.Add(name.GetString()!.Trim());
                }

                verbs = list;
                return list.Count > 0 && list.All(KnownVerbs.Contains);
            }

            if (!root.TryGetProperty("verb", out var verb) || verb.ValueKind != JsonValueKind.String)
                return false;
            var single = verb.GetString()!.Trim();
            verbs = new[] { single };
            return KnownVerbs.Contains(single);
        }
        catch
        {
            return false;
        }
    }

    public async Task<VerbResult> ExecuteAsync(string? payload, CancellationToken token = default)
    {
        var watch = Stopwatch.StartNew();
        VerbResult result;
        try
        {
            result = await ExecuteInnerAsync(payload, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = VerbResult.Fail("verb", "app_error", ex.Message);
        }

        return result with { Ms = result.Ms > 0 ? result.Ms : watch.ElapsedMilliseconds };
    }

    async Task<VerbResult> ExecuteInnerAsync(string? payload, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return VerbResult.Fail("verb", "bad_args", "payload が空です", fatal: true);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (Exception ex)
        {
            return VerbResult.Fail("verb", "bad_args",
                "payload の JSON 解析に失敗しました: " + ex.Message, fatal: true);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return VerbResult.Fail("verb", "bad_args",
                    "payload は JSON オブジェクトで指定してください", fatal: true);

            if (root.TryGetProperty("steps", out var steps))
            {
                if (steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() == 0)
                    return VerbResult.Fail("steps", "bad_args",
                        "steps は1手以上の配列で指定してください", fatal: true);
                var results = new List<VerbResult>();
                foreach (var step in steps.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    results.Add(await ExecuteOneAsync(step, inSteps: true, token).ConfigureAwait(false));
                }

                var firstBad = results.FirstOrDefault(r => !r.Ok);
                var data = new Dictionary<string, object?>
                {
                    ["steps"] = results.Select(r => (object?)r.ToJson()).ToList(),
                    ["count"] = results.Count,
                    ["failed"] = results.Count(r => !r.Ok),
                };
                if (root.TryGetProperty("id", out var stepsId) && stepsId.ValueKind == JsonValueKind.String)
                    data["id"] = stepsId.GetString();
                return firstBad is null
                    ? VerbResult.Success("steps", data)
                    : VerbResult.Fail("steps", firstBad.Status,
                        $"{results.Count}手のうち{results.Count(r => !r.Ok)}手が失敗しました"
                        + $"（最初の失敗は {firstBad.Verb}: {firstBad.Error?.Message}）",
                        hint: "手ごとの結果は data.steps にあります。通った手は取り消していません",
                        data: data);
            }

            return await ExecuteOneAsync(root, inSteps: false, token).ConfigureAwait(false);
        }
    }

    async Task<VerbResult> ExecuteOneAsync(JsonElement element, bool inSteps, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("verb", out var name)
            || name.ValueKind != JsonValueKind.String)
            return VerbResult.Fail("verb", "bad_args", "verb が要ります", fatal: !inSteps);
        var verb = name.GetString()!.Trim();
        if (!KnownVerbs.Contains(verb))
            return VerbResult.Fail(verb.Length == 0 ? "verb" : verb, "unknown_verb",
                $"知らない動詞です: {verb}（{string.Join(" / ", KnownVerbs.Order())}）",
                hint: "台帳とメモと保存は手元の do.py が持ちます。動詞に無い用事は shell の逃げ道へ",
                fatal: !inSteps);

        VerbResult result;
        try
        {
            var args = new VerbArgs(element.TryGetProperty("args", out var raw) ? raw : null);
            result = await DispatchAsync(verb, args, token).ConfigureAwait(false);
            if (element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                result.Data["id"] = id.GetString();
        }
        catch (BadArgsException ex)
        {
            result = VerbResult.Fail(verb, "bad_args", ex.Message, fatal: false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = VerbResult.Fail(verb, "app_error", ex.Message);
        }

        // 切ってあるカテゴリの値は、どの動詞の結果からもここで落とす。
        // status の中の音量、棚卸しの今の音量、開く系の結果に付く前面の
        // 窓が同じ口を通るので、動詞ごとに消し忘れる形にならない。
        // 実行そのものの判定はエンジンが済ませていて、ここは値の話だけだ
        ScopedValues.Redact(result.Data, _services.Snapshot.DisabledCategories);
        return result with { Ms = watch.ElapsedMilliseconds };
    }

    Task<VerbResult> DispatchAsync(string verb, VerbArgs args, CancellationToken token) => verb switch
    {
        "media.now" => Task.FromResult(MediaNow()),
        _ when verb.StartsWith("media.", StringComparison.Ordinal) => MediaAsync(verb, args, token),
        _ when verb.StartsWith("volume.", StringComparison.Ordinal) => Task.FromResult(Volume(verb, args)),
        "app.open" => OpenAppAsync(args, token),
        "app.list" => Task.FromResult(AppList()),
        "url.open" => OpenUrlAsync(args, token),
        "window.focus" => Task.FromResult(FromOpen(verb,
            _services.Windows.Focus(args.Text("title_contains"), args.Int("pid")))),
        "window.close" => CloseAsync(args, token),
        "window.list" => Task.FromResult(VerbResult.Success(verb, new()
        {
            ["windows"] = _services.Windows.Windows().Select(w => (object?)w.ToJson()).ToList(),
        })),
        "status" => Task.FromResult(Status(args)),
        "weather" => WeatherAsync(args, token),
        "warm.set" => WarmSetAsync(args, token),
        "warm.status" => Task.FromResult(_services.Warmer.Status()),
        "warm.now" => _services.Warmer.EnsureNowAsync(verb, token),
        "inventory.collect" => Task.FromResult(Inventory()),
        "memo.add" => Task.FromResult(MemoAdd(args)),
        "voice.wait" => Task.FromResult(VoiceWait(args)),
        "voice.sensitivity" => Task.FromResult(VoiceSensitivity(args)),
        "call.end" => EndCallAsync(token),
        _ => throw new BadArgsException($"振り分けの無い動詞です: {verb}"),
    };

    // ── call ───────────────────────────────────────────────────────────────

    /// <summary>
    /// 通話を終わらせる。判断はここに無い。通話の中の Muse が「用事が
    /// 済んで、伝える分が無い」と決めたときにだけ叩く道具で、叩かれたら
    /// 窓の終了の口（手動で切るのと同じ出口）をそのまま呼ぶ。推測の
    /// 判定（旧 CommandCallTracker）は挟まない。
    /// </summary>
    async Task<VerbResult> EndCallAsync(CancellationToken token)
    {
        if (_services.Call is not { } call)
            return VerbResult.Fail("call.end", "app_error",
                "通話を終わらせる口が窓へつながっていません",
                hint: "アプリの不具合です。手動で切ってください");
        if (!call.CallActive)
            return VerbResult.Fail("call.end", "no_call", "通話中ではありません",
                hint: "切る通話がありません。そのまま会話を続けてください");
        token.ThrowIfCancellationRequested();
        var ended = await call.EndCallAsync().ConfigureAwait(false);
        return ended
            ? VerbResult.Success("call.end", new() { ["ended"] = true })
            : VerbResult.Fail("call.end", "app_error",
                "通話を終わらせられませんでした",
                hint: "窓側の終了が通りませんでした。手動で切ってください");
    }

    // ── media ────────────────────────────────────────────────────────────────

    VerbResult MediaNow()
    {
        var sessions = _services.Media.Sessions();
        var data = new Dictionary<string, object?>
        {
            ["sessions"] = sessions.Select(s => (object?)s.ToJson()).ToList(),
        };
        var degraded = new List<string>();
        if (_services.Media.UnavailableReason is { } reason)
        {
            data["media_unavailable"] = reason;
            degraded.Add("smtc_unavailable");
        }

        return VerbResult.Success("media.now", data, degraded);
    }

    async Task<VerbResult> MediaAsync(string verb, VerbArgs args, CancellationToken token)
    {
        // アプリの動詞は media.resume（今ある再生を戻す）。media.play は
        // 手元の論理名（何かを開いて再生する）とぶつかるので、ここでは
        // 互換のための別名として同じ操作に落とすだけだ
        var action = verb["media.".Length..] is "resume" ? "play" : verb["media.".Length..];
        double? seek = null, delta = null;
        if (action == "seek")
        {
            seek = args.Number("sec");
            delta = args.Number("delta_sec");
            if (seek is null && delta is null)
                throw new BadArgsException("media.seek には sec か delta_sec が要ります");
            if (seek is not null && delta is not null)
                throw new BadArgsException("sec と delta_sec はどちらかだけにしてください");
        }

        var session = args.Text("session");
        var outcome = await _services.Media.ControlAsync(action, session, seek, delta, token)
            .ConfigureAwait(false);
        if (!outcome.Found)
        {
            // メディアキーで代用するかどうかはアプリが決めない。トグルで
            // 逆に鳴り出す事故があるので、明示指定のときだけ送る
            if (args.Flag("fallback_key") == true && action != "seek")
            {
                var sent = _services.Media.SendMediaKey(action);
                return VerbResult.Success(verb, new()
                {
                    ["sent_media_key"] = sent,
                    ["title"] = null,
                    ["app"] = null,
                }, new[] { "no_smtc_session_media_key_sent", "result_unverified" });
            }

            var data = new Dictionary<string, object?> { ["session"] = session };
            if (_services.Media.UnavailableReason is { } reason) data["media_unavailable"] = reason;
            return VerbResult.Fail(verb, "no_session",
                session is null ? "再生中のものがありません" : $"セッション {session} がありません",
                hint: "「何も鳴っていません」と言ってください。メディアキーで試すなら fallback_key:true",
                data: data);
        }

        var before = outcome.Before;
        var after = outcome.After ?? before;
        var result = new Dictionary<string, object?>
        {
            ["app"] = after?.App,
            ["title"] = after?.Title,
            ["artist"] = after?.Artist,
            ["album"] = after?.Album,
            ["state_before"] = before?.State,
            ["state_after"] = after?.State,
            ["position_sec"] = after?.PositionSec,
            ["duration_sec"] = after?.DurationSec,
        };
        if (action is "next" or "prev") result["title_before"] = before?.Title;
        if (action == "seek") result["position_before"] = before?.PositionSec;
        // 止める前の曲名を必ず残す。止めた後だとセッションが消えていることがある
        if (action is "stop" or "pause")
        {
            result["title"] = before?.Title ?? after?.Title;
            result["artist"] = before?.Artist ?? after?.Artist;
            result["album"] = before?.Album ?? after?.Album;
        }

        if (!outcome.Accepted)
        {
            if (args.Flag("fallback_key") == true && action != "seek")
            {
                result["sent_media_key"] = _services.Media.SendMediaKey(action);
                return VerbResult.Success(verb, result,
                    outcome.Degraded.Append("smtc_unsupported_media_key_sent").Append("result_unverified"));
            }

            return VerbResult.Fail(verb, "unsupported",
                outcome.UnsupportedReason ?? $"{after?.App} が {action} を受け付けませんでした",
                hint: "メディアキーへ落とすなら fallback_key:true。曲名は data に残してあります",
                data: result, degraded: outcome.Degraded);
        }

        return VerbResult.Success(verb, result, outcome.Degraded);
    }

    // ── volume ───────────────────────────────────────────────────────────────

    VerbResult Volume(string verb, VerbArgs args)
    {
        var before = _services.Volume.Get();
        if (verb == "volume.get")
            return VerbResult.Success(verb, new()
            {
                ["volume"] = before.Volume,
                ["volume_after"] = before.Volume,   // do.py の PowerShell 経路と同じ名前でも読めるように
                ["muted"] = before.Muted,
                ["device"] = before.Device,
            });

        switch (verb)
        {
            case "volume.set":
            {
                var value = args.Int("value")
                            ?? throw new BadArgsException("volume.set には value（0〜100）が要ります");
                if (value is < 0 or > 100)
                    throw new BadArgsException($"value は0〜100にしてください: {value}");
                _services.Volume.SetVolume(value);
                // 「音量30にして」と言って無音のままなのは、明らかに意図と違う
                if (value > 0 && before.Muted) _services.Volume.SetMuted(false);
                break;
            }
            case "volume.up":
            case "volume.down":
            {
                var step = args.Int("step") ?? 10;
                if (step is <= 0 or > 100)
                    throw new BadArgsException($"step は1〜100にしてください: {step}");
                var target = Math.Clamp(before.Volume + (verb == "volume.up" ? step : -step), 0, 100);
                _services.Volume.SetVolume(target);
                if (target > 0 && before.Muted) _services.Volume.SetMuted(false);
                break;
            }
            case "volume.mute":
                _services.Volume.SetMuted(args.Flag("muted") ?? !before.Muted);
                break;
        }

        var after = _services.Volume.Get();
        _services.Snapshot.NoteVolume(after);
        return VerbResult.Success(verb, new()
        {
            ["volume_before"] = before.Volume,
            ["volume_after"] = after.Volume,
            ["muted_before"] = before.Muted,
            ["muted"] = after.Muted,
            ["device"] = after.Device,
        });
    }

    // ── 開く系 ───────────────────────────────────────────────────────────────

    static VerbResult FromOpen(string verb, OpenOutcome outcome) =>
        outcome.ErrorCode is null
            ? VerbResult.Success(verb, outcome.Data, outcome.Degraded)
            : VerbResult.Fail(verb, outcome.ErrorCode, outcome.ErrorMessage ?? outcome.ErrorCode,
                data: outcome.Data, degraded: outcome.Degraded);

    async Task<VerbResult> OpenAppAsync(VerbArgs args, CancellationToken token)
    {
        // 受け口は2つの形。台帳で解決済みの target（exe / shortcut / uri /
        // aumid / folder）と、名前だけの query。平たい path / app_id / label は
        // 互換形として残す
        string? path = args.Text("path"), appId = args.Text("app_id"), uri = null,
            arguments = args.Text("args"), cwd = args.Text("cwd"), type = null;
        if (args.Raw("target") is { ValueKind: System.Text.Json.JsonValueKind.Object } target)
        {
            var targetArgs = new VerbArgs(target);
            type = targetArgs.Text("type")?.Trim().ToLowerInvariant();
            if (type is not ("exe" or "shortcut" or "uri" or "aumid" or "folder"))
                throw new BadArgsException(
                    $"target.type は exe / shortcut / uri / aumid / folder のどれかで指定してください: {type}");
            path = targetArgs.Text("path") ?? path;
            appId = targetArgs.Text("app_id") ?? appId;
            uri = targetArgs.Text("uri");
            arguments = targetArgs.Text("arguments") ?? arguments;
            cwd = targetArgs.Text("working_dir") ?? cwd;
            if (type is "exe" or "shortcut" or "folder" && path is null)
                throw new BadArgsException($"target.type={type} には path が要ります");
            if (type == "uri" && uri is null) throw new BadArgsException("target.type=uri には uri が要ります");
            if (type == "aumid" && appId is null)
                throw new BadArgsException("target.type=aumid には app_id が要ります");
        }
        var request = new OpenAppRequest(
            path, appId, args.Text("label"), arguments, args.Text("process"), args.Rect(),
            WaitSec(args, 8), cwd, args.Flag("new") ?? false, uri, args.Text("query"), type);
        if (request.Path is null && request.AppId is null && request.Uri is null
            && request.Query is null && request.Label is null)
            throw new BadArgsException("app.open には target か query（互換形なら path / app_id / label）が要ります");
        var result = FromOpen("app.open",
            await _services.Windows.OpenAppAsync(request, token).ConfigureAwait(false));
        return result;
    }

    // よく使うアプリの台帳は手元（Muse側）が持つ。ここは台帳へ登録する
    // 材料（スタートメニューのショートカット名とパス）を返すだけで、
    // 開く方は app.open が登録済みパス／ショートカットをそのまま受ける。
    VerbResult AppList()
    {
        var list = _services.Windows.InstalledApps();
        return VerbResult.Success("app.list", new()
        {
            ["apps"] = list.Select(a => (object?)a.ToJson()).ToList(),
            ["count"] = list.Count,
            ["source"] = "start_menu",
        });
    }

    async Task<VerbResult> OpenUrlAsync(VerbArgs args, CancellationToken token)
    {
        var url = args.RequireText("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            throw new BadArgsException(
                "url は http / https の絶対 URL にしてください（ファイルや独自スキームは shell の逃げ道へ）");
        var browserPath = args.Text("browser_path");
        if (browserPath is null
            && args.Raw("browser_target") is { ValueKind: System.Text.Json.JsonValueKind.Object } browser)
            browserPath = new VerbArgs(browser).Text("path");
        var request = new OpenUrlRequest(url, args.Rect(), browserPath,
            args.Flag("new_window") ?? true, WaitSec(args, 5));
        return FromOpen("url.open",
            await _services.Windows.OpenUrlAsync(request, token).ConfigureAwait(false));
    }

    async Task<VerbResult> CloseAsync(VerbArgs args, CancellationToken token)
    {
        if (args.Text("title_contains") is null && args.Int("pid") is null)
            throw new BadArgsException("window.close には title_contains か pid が要ります");
        return FromOpen("window.close", await _services.Windows.CloseAsync(
            args.Text("title_contains"), args.Int("pid"),
            args.Flag("force") ?? false, token).ConfigureAwait(false));
    }

    static int WaitSec(VerbArgs args, int fallback)
    {
        var wait = args.Int("wait_sec") ?? fallback;
        if (wait is < 0 or > 60) throw new BadArgsException($"wait_sec は0〜60にしてください: {wait}");
        return wait;
    }

    // ── status / weather / warm ─────────────────────────────────────────────

    VerbResult Status(VerbArgs args)
    {
        var fresh = args.Flag("fresh") ?? false;
        // 保持分をそのまま返す。採取し直すのは fresh のときだけ。
        // まだ1回も採取していなければ、無いものを返すより1回取る
        var snapshot = fresh || _services.Snapshot.Last is null
            ? _services.Snapshot.Capture(fresh)
            : _services.Snapshot.Last!;
        var data = _services.Snapshot.Json(snapshot);
        var degraded = new List<string>();
        var age = (int)(DateTimeOffset.Now - snapshot.At).TotalSeconds;
        data["age_sec"] = Math.Max(0, age);
        if (!fresh && age > 120) degraded.Add("snapshot_stale");
        // スナップショットの部分は同一の形のまま、status だけに構成を足す
        try
        {
            data["monitors"] = _services.Windows.Monitors()
                .Select(m => (object?)m.ToJson()).ToList();
            data["windows"] = _services.Windows.Windows()
                .Select(w => (object?)w.ToJson()).ToList();
        }
        catch (Exception ex) { degraded.Add("monitors_unavailable: " + ex.Message); }
        return VerbResult.Success("status", data, degraded);
    }

    async Task<VerbResult> WeatherAsync(VerbArgs args, CancellationToken token)
    {
        if (args.Number("latitude") is { } latitude && args.Number("longitude") is { } longitude)
        {
            // 台帳が正本。渡された地点を覚えて、変わっていたら取り直す
            await _services.Weather.NoteLocationAsync(new WeatherLocation(
                args.Text("place") ?? _services.Weather.Location.Place,
                latitude, longitude,
                args.Text("timezone") ?? _services.Weather.Location.Timezone), token)
                .ConfigureAwait(false);
        }
        else if (args.Has("latitude") || args.Has("longitude"))
        {
            throw new BadArgsException("latitude と longitude は両方指定してください");
        }

        return await _services.Weather.GetAsync(args.Int("when"), args.Flag("fresh") ?? false, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 導入の棚卸し。読み取りだけで、資格情報・Cookie・履歴・ブックマークは
    /// 集めない。services の logged_in はアプリの痕跡からは確定できないので
    /// 常に null にし、入っている根拠だけを1行残す。推測で true にすると、
    /// 導入の提案が「使えるはず」で外れる。
    /// </summary>
    VerbResult Inventory()
    {
        var apps = _services.Windows.InstalledApps();
        var degraded = new List<string>();
        IReadOnlyList<string> outputs = Array.Empty<string>(), mics = Array.Empty<string>();
        try { (outputs, mics) = _services.Windows.AudioDevices(); }
        catch { degraded.Add("audio_devices_unavailable"); }
        int? volume = null;
        try { volume = _services.Volume.Get().Volume; } catch { degraded.Add("volume_unavailable"); }
        static string Key(string name) => new string(name.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        var known = new (string Key, string[] Hints)[]
        {
            ("spotify", new[] { "spotify" }), ("youtube", new[] { "youtube" }),
            ("netflix", new[] { "netflix" }), ("amazon-prime", new[] { "prime video" }),
            ("discord", new[] { "discord" }), ("steam", new[] { "steam" }),
        };
        var services = new List<object?>();
        foreach (var (key, hints) in known)
        {
            var hit = apps.FirstOrDefault(a => hints.Any(h =>
                a.Name.Contains(h, StringComparison.OrdinalIgnoreCase)));
            services.Add(new Dictionary<string, object?>
            {
                ["key"] = key,
                ["logged_in"] = null,
                ["evidence"] = hit is not null
                    ? $"アプリ「{hit.Name}」が入っています。ログインは確認していません"
                    : "アプリは見当たりません。ブラウザで使う場合はログインを確認していません",
                ["installed"] = hit is not null,
            });
        }
        var browsers = apps.Where(a => new[] { "chrome", "edge", "firefox", "brave", "opera", "vivaldi" }
                .Any(h => a.Name.Contains(h, StringComparison.OrdinalIgnoreCase)))
            .Select(a => (object?)Key(a.Name)).Distinct().ToList();
        return VerbResult.Success("inventory.collect", new()
        {
            ["collected_at"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["apps"] = apps.Select(a =>
            {
                var json = a.ToJson(); json["key"] = Key(a.Name); return (object?)json;
            }).ToList(),
            ["services"] = services,
            ["browsers"] = browsers,
            ["monitors"] = _services.Windows.Monitors().Select(m => (object?)m.ToJson()).ToList(),
            ["audio_devices"] = outputs.Cast<object?>().ToList(),
            ["microphones"] = mics.Cast<object?>().ToList(),
            ["current_volume"] = volume,
        }, degraded);
    }

    /// <summary>PC のファイルへ1行追記。フォルダが無ければ作らずに not_found。</summary>
    static VerbResult MemoAdd(VerbArgs args)
    {
        var path = args.RequireText("path");
        var text = args.RequireText("text");
        if (!Path.IsPathFullyQualified(path))
            throw new BadArgsException("memo.add の path は絶対パスで指定してください");
        var folder = Path.GetDirectoryName(path) ?? "";
        if (!Directory.Exists(folder))
            return VerbResult.Fail("memo.add", "not_found", $"フォルダがありません: {folder}",
                data: new() { ["path"] = path });
        File.AppendAllText(path, text.TrimEnd('\r', '\n') + Environment.NewLine);
        return VerbResult.Success("memo.add", new() { ["path"] = path, ["chars"] = text.Length });
    }

    /// <summary>
    /// 言い終わりの待ち。config が来たら検証して voice フォルダの
    /// endpointing.json へ原子的に書き、来なければ今効いている値を返す。
    ///
    /// パスは引数で受けない。置き場はアプリのもので、送る側に決めさせると
    /// 「書けたが読み手は別の場所を見ている」が起きる。倍率も受けない。
    /// 台帳の倍率を個々のミリ秒まで展開するのは endpointing.py の仕事で、
    /// アプリは展開済みの config だけを知っている。
    ///
    /// 壊れた config は書かずに弾く。読み手は壊れたファイルでは既定値へ
    /// 落ちる作りなので、書いてしまうと今効いている待ちが黙って消える。
    /// 発話のたびに読み直す側が居るので、書き換えは一時ファイルからの
    /// 置き換えにして、途中の中身を読ませない。
    /// </summary>
    VerbResult VoiceWait(VerbArgs args)
    {
        var loader = new EndpointingConfigLoader(_services.VoiceDataDirectory);
        if (args.Raw("config") is not { } raw)
            return VerbResult.Success("voice.wait", VoiceWaitData(loader, loader.Current(), written: false));

        if (!EndpointingConfig.TryValidate(raw, out var config, out var error))
            return VerbResult.Fail("voice.wait", "bad_args", error!,
                hint: "今の endpointing.json はそのまま残してあります。"
                      + "endpointing.py の render_config が出した形で送り直してください",
                data: VoiceWaitData(loader, loader.Current(), written: false));

        Directory.CreateDirectory(_services.VoiceDataDirectory);
        var tmp = loader.Path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(raw, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                WriteIndented = true,
            }) + Environment.NewLine);
            File.Move(tmp, loader.Path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 掃除の失敗で結果を変えない */ }
        }

        // 返事の数字は、置いたファイルを読み手で読んだ分から作る。検証した
        // 中身と読める中身が食い違っていたら、ここで気づける形にしておく
        var loaded = loader.Current();
        var data = VoiceWaitData(loader, loaded, written: true);
        return Math.Abs(loaded.Scale - config.Scale) < 0.0005
            ? VerbResult.Success("voice.wait", data)
            : VerbResult.Fail("voice.wait", "app_error",
                $"endpointing.json は書けましたが、読み直した倍率が {loaded.Scale} で、"
                + $"送られた {config.Scale} と違います",
                hint: "ファイルの中身を見てください", data: data);
    }

    /// <summary>
    /// 合言葉の感度。voice.wait と同じ形で、config が来たら検証して
    /// wake-sensitivity.json へ原子的に書き、来なければ今の値を返す。
    /// 部屋とマイクで最適が違うので、利用者の Muse が「もっと敏感に」
    /// 「誤爆が多い」を聞いて会話で合わせるための口。聞き取り側は
    /// 区間のたびに読み直すので、再起動は要らず次の一言から効く。
    /// </summary>
    VerbResult VoiceSensitivity(VerbArgs args)
    {
        var loader = new WakeSensitivityConfigLoader(_services.VoiceDataDirectory);
        Dictionary<string, object?> Data(bool written) => new()
        {
            ["written"] = written,
            ["config"] = loader.Current().ToJson(),
            ["config_exists"] = File.Exists(loader.Path),
            ["path"] = loader.Path,
            ["applies_from"] = "next_utterance",
        };
        if (args.Raw("config") is not { } raw)
            return VerbResult.Success("voice.sensitivity", Data(written: false));
        if (!WakeSensitivityConfig.TryValidate(raw, out _, out var error))
            return VerbResult.Fail("voice.sensitivity", "bad_args", error!,
                hint: "今の wake-sensitivity.json はそのまま残してあります",
                data: Data(written: false));
        Directory.CreateDirectory(_services.VoiceDataDirectory);
        var tmp = loader.Path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(raw, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                WriteIndented = true,
            }) + Environment.NewLine);
            File.Move(tmp, loader.Path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 掃除の失敗で結果を変えない */ }
        }
        return VerbResult.Success("voice.sensitivity", Data(written: true));
    }

    static Dictionary<string, object?> VoiceWaitData(
        EndpointingConfigLoader loader, EndpointingConfig config, bool written) => new()
    {
        ["written"] = written,
        ["scale"] = config.Scale,
        ["wait_ms_examples"] = config.WaitMsExamples(),
        // ファイルが無いときの1.0は「ふつうに設定した」ではなく組み込みの既定値
        ["config_exists"] = File.Exists(loader.Path),
        ["path"] = loader.Path,
    };

    async Task<VerbResult> WarmSetAsync(VerbArgs args, CancellationToken token)
    {
        if (args.Flag("clear") == true)
        {
            _services.Warmer.Set(null);
            return VerbResult.Success("warm.set", new()
            {
                ["configured"] = false,
                ["warmed"] = false,
                ["note"] = "温める先を消しました。開いているウィンドウは閉じていません",
            });
        }

        _services.Warmer.Set(WarmTarget.FromArgs(args));
        // 決まったその場で1回温める。次の定期確認まで待つ意味は無い
        return args.Flag("now") == false
            ? _services.Warmer.Status("warm.set")
            : await _services.Warmer.EnsureNowAsync("warm.set", token).ConfigureAwait(false);
    }
}
