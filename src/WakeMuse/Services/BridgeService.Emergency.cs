using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WakeMuse.BridgeEngine;

namespace WakeMuse.Services;

/// <summary>
/// 非常用経路。状態確認・緊急停止・ログ確認・再起動・ジョブの打ち切りを、
/// 本道とは別のコレクション（muse_emergency）、別の HttpClient、別の認証、
/// 別のポーリングで受ける。門が共通だと本道と同じ詰まり方をするためで、
/// ここは本道の状態を一切見ずに拾う。撮影のような通常の作業とシェルは入れない。
/// 入れると経路の性格がぼやけて、普段の作業が非常用に流れ込む。
///
/// 受ける条件は「中継に認証されたレコードであること」だけにした。セッションも
/// 管理者モードも承認も見ない。理由は素直で、非常用が要るのは詰まっているときで、
/// その詰まりの間にセッションは平気で切れる。切れたら止められないのでは、
/// 経路を2本にした意味が無い。ここでできるのは読むことと止めることだけで、
/// 再起動も必ず通常権限で戻る。普段許していないことは、非常用でもできない。
/// 古いレコードが後から発火しないよう有効期限の既定値（5分）だけ置いてあるが、
/// これも送る側が validForSec で延ばすか 0 で外せる。
///
/// 非常用の中は1件ずつ順番に処理する。各操作に上限があるので待たされても
/// 上限が決まっているし、「止めてから状態を見る」という送る側の順序がそのまま残る。
/// </summary>
public sealed partial class BridgeService
{
    const int EmergencyPollIntervalMs = 1000;
    static readonly TimeSpan EmergencyValidForDefault = TimeSpan.FromMinutes(5);

    readonly HttpClient _emergencyHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    readonly CancellationTokenSource _emergencyCts = new();
    string? _emergencyToken;
    Task? _emergencyLoop;
    bool _emergencyCollectionMissing; // コレクションが無い環境では、間隔を空けて様子だけ見る

    // ── 画面のボタンから ─────────────────────────────────────────────────────

    /// <summary>
    /// 緊急停止ボタン用。中継経由の緊急停止とまったく同じ処理を通すので、
    /// どちらで止めても結果が揃う。中継が死んでいても停止そのものは効き、
    /// 書けなかった分はログの行に出る。画面側はボタンを1つ置いてこれを呼ぶだけでよい。
    /// </summary>
    public void RequestEmergencyStop()
    {
        _ = Task.Run(async () =>
        {
            var outcome = await EmergencyStopBridgeAsync(new EmergencyStopOptions());
            AddLine("result", outcome.Text, "緊急停止");
            RaiseUpdated();
        });
    }

    // ── ポーリング ───────────────────────────────────────────────────────────

    async Task EmergencyLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var delay = EmergencyPollIntervalMs;
            try
            {
                if (!S.PcOn) { await Task.Delay(500, token); continue; }
                if (_config is null) TryLoadConfig();
                if (_config is not null && await EnsureEmergencyAuthAsync(token))
                {
                    var node = await EmergencyRequestAsync(HttpMethod.Get,
                        $"/api/collections/{EmergencyCollection}/records?page=1&perPage=20"
                        + "&filter=" + Uri.EscapeDataString("status = \"pending\"")
                        + "&sort=" + Uri.EscapeDataString("created"), null, token);
                    _emergencyCollectionMissing = false;
                    if (node?["items"] is JsonArray items)
                    {
                        foreach (var item in items)
                        {
                            if (token.IsCancellationRequested) return;
                            var id = NodeString(item, "id");
                            if (id is null || !TryMarkSeen("emergency:" + id)) continue;
                            await HandleEmergencyAsync(
                                id,
                                (NodeString(item, "action") ?? "").Trim().ToLowerInvariant(),
                                NodeString(item, "payload"),
                                NodeDate(item, "created") ?? DateTime.UtcNow,
                                token);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (EmergencyHttpException ex) when (ex.Status == 404)
            {
                // muse_emergency がまだ無い環境。本道は普通に動くので、うるさくせず
                // 間隔を空けて様子を見る（作られたらそのまま動き出す）
                if (!_emergencyCollectionMissing)
                {
                    _emergencyCollectionMissing = true;
                    AddLine("error", "非常用コレクション（muse_emergency）が中継にありません。"
                                     + "本道は動きますが、緊急停止や状態確認は中継からは届きません");
                }

                delay = 30000;
            }
            catch
            {
                // 中継の瞬断は次の拍で回復を試す。非常用が自分で止まるのが一番まずい
                delay = 3000;
            }

            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    async Task<bool> EnsureEmergencyAuthAsync(CancellationToken token)
    {
        if (_emergencyToken is not null) return true;
        if (_config is null) return false;
        var node = await EmergencyRequestAsync(HttpMethod.Post,
            $"/api/collections/{AuthCollection}/auth-with-password",
            new Dictionary<string, object?>
            {
                ["identity"] = _config.Email,
                ["password"] = _config.Password,
            }, token);
        _emergencyToken = node?["token"]?.GetValue<string>();
        return _emergencyToken is not null;
    }

    sealed class EmergencyHttpException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    /// <summary>
    /// 非常用の HTTP。本道の RequestAsync と違って、失敗は例外で知らせる。
    /// 緊急停止の報告が書き込み失敗の件数を数えるためで、握りつぶすと
    /// 部分失敗が成功に見えてしまう。
    /// </summary>
    async Task<JsonNode?> EmergencyRequestAsync(HttpMethod method, string path,
        Dictionary<string, object?>? payload, CancellationToken token)
    {
        if (_config is null) throw new InvalidOperationException("中継が未設定です");
        using var req = new HttpRequestMessage(method, _config.Url + path);
        if (_emergencyToken is not null)
            req.Headers.TryAddWithoutValidation("Authorization", _emergencyToken);
        if (payload is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var res = await _emergencyHttp.SendAsync(req, token);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _emergencyToken = null; // 次の拍で認証し直す
            throw new EmergencyHttpException((int)res.StatusCode, "非常用の認証が切れていました");
        }

        if (!res.IsSuccessStatusCode)
            throw new EmergencyHttpException((int)res.StatusCode,
                $"中継が {(int)res.StatusCode} を返しました（{method} {path.Split('?')[0]}）");
        var text = await res.Content.ReadAsStringAsync(token);
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    // ── 操作の振り分け ───────────────────────────────────────────────────────

    async Task HandleEmergencyAsync(string id, string action, string? payloadJson,
        DateTime createdUtc, CancellationToken token)
    {
        var payload = EmergencyPayload.Parse(payloadJson);
        if (payload.Error is not null)
        {
            await FinishEmergencyAsync(id, "failed", "", payload.Error, -1, null, token);
            return;
        }

        // 非常用だけは有効期限の既定値を持つ。何時間も前の緊急停止が、再接続の
        // 瞬間に今の作業を落とす形を避けるためで、上限ではない
        var validFor = payload.ValidForSpecified ? payload.ValidFor : EmergencyValidForDefault;
        if (validFor is { } limit && DateTime.UtcNow - createdUtc > limit)
        {
            await FinishEmergencyAsync(id, "expired", "",
                $"有効期限（{Describe(limit)}）を過ぎていたため実行しませんでした。必要なら送り直してください",
                -1, null, token);
            return;
        }

        try
        {
            switch (action)
            {
                case "status":
                    await FinishEmergencyAsync(id, "done", DescribeStatus(), "", 0,
                        JsonSerializer.Serialize(StatusSnapshot()), token);
                    break;
                case "log":
                    await LogActionAsync(id, payload, token);
                    break;
                case "job_cancel":
                    await JobCancelActionAsync(id, payload, token);
                    break;
                case "emergency_stop":
                {
                    await MarkEmergencyRunningAsync(id, token);
                    var outcome = await EmergencyStopBridgeAsync(payload.StopOptions());
                    AddLine("result", outcome.Text, "緊急停止");
                    await FinishEmergencyAsync(id, outcome.FullySucceeded ? "done" : "failed",
                        outcome.Text, "", outcome.FullySucceeded ? 0 : -1, outcome.Json, token);
                    break;
                }
                case "restart":
                    await RestartActionAsync(id, payload, token);
                    break;
                default:
                    await FinishEmergencyAsync(id, "failed", "",
                        $"知らない action です: {action}（status / log / job_cancel / emergency_stop / restart）",
                        -1, null, token);
                    break;
            }
        }
        catch (Exception ex)
        {
            // 1件の失敗で非常用ループを止めない。結果を書くこと自体が失敗したら諦める
            try
            {
                await FinishEmergencyAsync(id, "failed", "", $"{ex.GetType().Name}: {ex.Message}", -1, null, token);
            }
            catch { /* 中継に書けないときは、こちらに残せる場所が無い */ }
        }
    }

    Task MarkEmergencyRunningAsync(string id, CancellationToken token) =>
        EmergencyRequestAsync(HttpMethod.Patch,
            $"/api/collections/{EmergencyCollection}/records/{id}",
            new Dictionary<string, object?> { ["status"] = "running" }, token);

    Task FinishEmergencyAsync(string id, string status, string stdout, string stderr,
        int exitCode, string? resultJson, CancellationToken token) =>
        EmergencyRequestAsync(HttpMethod.Patch,
            $"/api/collections/{EmergencyCollection}/records/{id}",
            new Dictionary<string, object?>
            {
                ["status"] = status,
                ["stdout"] = Truncate(stdout),
                ["stderr"] = Truncate(stderr),
                ["exit_code"] = exitCode,
                ["result"] = resultJson,
            }, token);

    // ── 状態確認とログ ───────────────────────────────────────────────────────

    Dictionary<string, object?> StatusSnapshot()
    {
        var engine = _engine.GetStatus();
        return new Dictionary<string, object?>
        {
            ["pid"] = Environment.ProcessId,
            ["startedUtc"] = FormatPbDate(_bridgeStartedUtc),
            ["elevated"] = IsCurrentProcessElevated,
            ["adminMode"] = AdminMode,
            ["sessionActive"] = SessionActive,
            ["sessionOpen"] = SessionOpen,
            ["pcControl"] = S.PcOn,
            ["permissionLevel"] = (int)S.Level,
            ["sessionUntilUtc"] = SessionUntilUtc is { } until ? FormatPbDate(until) : null,
            ["connected"] = Connected,
            ["intakeBlocked"] = IntakeBlockedReason(),
            ["generation"] = engine.Generation,
            ["dispatchSuspended"] = engine.DispatchSuspended,
            ["dispatchSuspendedReason"] = engine.SuspendedReason,
            ["running"] = engine.Running.Select(SnapshotJson).ToList(),
            ["queued"] = engine.Queued.Select(SnapshotJson).ToList(),
            ["jobs"] = engine.Jobs.Select(SnapshotJson).ToList(),
            // 互換のために残す欄。承認待ちは廃止したので常に空
            ["approvals"] = Array.Empty<object>(),
        };
    }

    static Dictionary<string, object?> SnapshotJson(ExecutionSnapshot s) => new()
    {
        ["id"] = s.Id,
        ["kind"] = s.Kind,
        ["lane"] = s.Lane,
        ["purpose"] = s.Purpose,
        ["job"] = s.IsJob,
        ["status"] = RecordStatus(s.Status),
        ["priority"] = s.Priority,
        ["queuedUtc"] = FormatPbDate(s.QueuedUtc),
        ["startedUtc"] = s.StartedUtc is { } a ? FormatPbDate(a) : null,
        ["finishedUtc"] = s.FinishedUtc is { } b ? FormatPbDate(b) : null,
        ["elapsedSec"] = s.Elapsed?.TotalSeconds,
        ["progress"] = s.Progress,
        ["progressPercent"] = s.ProgressPercent,
        ["processIds"] = s.ProcessIds,
        ["exitCode"] = s.ExitCode,
    };

    string? IntakeBlockedReason() =>
        _restartInProgress ? "再起動の処理中です"
        : _adminStopInitiated ? "管理者モードの停止処理中です（再起動に失敗した場合は非常用の restart で戻してください）"
        : _pendingRestart != RestartTarget.None ? "再起動を待っています"
        : null;

    string DescribeStatus()
    {
        var engine = _engine.GetStatus();
        var lines = new List<string>
        {
            $"実行中 {engine.Running.Count} 件、待機中 {engine.Queued.Count} 件、"
            + $"未取り込み 0 件、ジョブ {engine.Jobs.Count} 件"
            + $"（PC操作{(SessionActive ? "オン" : "オフ")}、管理者モード{(AdminMode ? "中" : "外")}、"
            + $"{(IsCurrentProcessElevated ? "昇格" : "通常権限")}、PID {Environment.ProcessId}）",
        };
        if (engine.SuspendedReason is not null) lines.Add("拾い直しを止めています: " + engine.SuspendedReason);
        if (IntakeBlockedReason() is { } blocked) lines.Add("取り込みを止めています: " + blocked);
        foreach (var s in engine.Running)
            lines.Add($"  実行中 {s.Kind}{(s.IsJob ? "（ジョブ）" : "")} {s.Id} "
                      + $"{(s.Elapsed is { } e ? Describe(e) : "")} "
                      + $"{(s.ProcessIds.Count > 0 ? "PID " + string.Join(",", s.ProcessIds) + " " : "")}{s.Purpose}");
        foreach (var s in engine.Queued)
            lines.Add($"  待機中 {s.Kind}{(s.IsJob ? "（ジョブ）" : "")} {s.Id} レーン {s.Lane} 優先度 {s.Priority} {s.Purpose}");
        return string.Join("\n", lines);
    }

    async Task LogActionAsync(string id, EmergencyPayload payload, CancellationToken token)
    {
        if (payload.Id is null)
        {
            // 対象の指定が無ければブリッジのログ行の末尾。命令の中身は書かない。
            List<MuseLogLine> lines;
            lock (_linesLock) lines = _lines.ToList();
            var text = string.Join("\n", lines.TakeLast(80)
                .Select(l => l.Summary is null ? $"[{l.Role}] {l.Text}" : $"[{l.Role}] {l.Summary}\n{l.Text}"));
            // 非常用経路そのものは範囲の外だが、値の話は別だ。ログ行は結果の
            // 写しなので、絞る前に書かれた音量や前面の題名が残っている。
            // 返す直前に今の設定で伏せる（切るのは末尾を取る前。途中で
            // 切れた JSON は値の終わりが読めないため）
            text = ScopedLog(text)!;
            if (text.Length > payload.MaxChars) text = text[^payload.MaxChars..];
            await FinishEmergencyAsync(id, "done", text, "", 0, null, token);
            return;
        }

        var tail = ScopedLogTail(payload.Id, payload.MaxChars);
        if (tail is null)
        {
            await FinishEmergencyAsync(id, "failed", "",
                "その ID の実行は見つかりませんでした（直近100件より古いか、このプロセスの仕事ではありません）",
                -1, null, token);
            return;
        }

        var snapshot = _engine.Get(payload.Id);
        await FinishEmergencyAsync(id, "done", tail, "", 0,
            snapshot is null ? null : JsonSerializer.Serialize(SnapshotJson(snapshot)), token);
    }

    // ── ジョブの打ち切り・緊急停止・再起動 ───────────────────────────────────

    async Task JobCancelActionAsync(string id, EmergencyPayload payload, CancellationToken token)
    {
        if (payload.Id is null)
        {
            await FinishEmergencyAsync(id, "failed", "", "job_cancel の payload に id がありません", -1, null, token);
            return;
        }

        if (_engine.Get(payload.Id) is { FinishedUtc: not null } finished)
        {
            await FinishEmergencyAsync(id, "done",
                $"その実行は既に終わっています（{RecordStatus(finished.Status)}）。", "", 0,
                JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["folded"] = true,
                    ["snapshot"] = SnapshotJson(finished),
                    ["logTail"] = ScopedLogTail(payload.Id),
                }), token);
            return;
        }

        var report = await _engine.CancelJobAsync(payload.Id, payload.FoldGrace);
        if (!report.Found)
        {
            await FinishEmergencyAsync(id, "failed", "",
                "その ID の実行は見つかりませんでした（直近100件より古いか、このプロセスの仕事ではありません）",
                -1, null, token);
            return;
        }

        var text = report.Folded
            ? $"打ち切って畳みました（{RecordStatus(report.Result!.Status)}）。"
            : "打ち切りは届けましたが、猶予の間に畳みませんでした。取り消しを見ない仕事の可能性があり、"
              + "状態確認で残っているかを見てください。畳まないままなら再起動が最後の手です。";
        await FinishEmergencyAsync(id, report.Folded ? "done" : "failed", text, "",
            report.Folded ? 0 : -1,
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["folded"] = report.Folded,
                ["snapshot"] = report.Snapshot is null ? null : SnapshotJson(report.Snapshot),
                ["logTail"] = ScopedLog(report.Result?.LogTail) ?? ScopedLogTail(payload.Id),
            }), token);
    }

    sealed record StopOutcome(string Text, string Json, bool FullySucceeded);

    /// <summary>
    /// 緊急停止の全部。エンジンが止めるのは実行中と待機中で、それだけでは
    /// 「復旧直後に古い命令が一気に走る」形が残る。まだ取り込んでいない
    /// 中継の pending も同じ操作で捨てる。捨てる範囲は停止が終わった
    /// 時点までに置かれていた分で、後から置かれた命令は通常通り受ける。
    /// 本道を止めたままにする状態は持たない。
    /// </summary>
    async Task<StopOutcome> EmergencyStopBridgeAsync(EmergencyStopOptions options)
    {
        // 取り込みと競合させない。本道のポーリングが中継の瞬断で長く掴んでいる
        // 場合に非常用まで一緒に待たされないよう、門の待ちにも上限を付ける
        var gateHeld = await _intakeGate.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var report = await _engine.EmergencyStopAsync(options);
            var cutoff = DateTime.UtcNow;
            var (discardedIds, discardFailures) = await DiscardPendingAsync(cutoff);
            var text = report.Summary()
                       + (discardedIds.Count > 0
                           ? $" 未取り込みの {discardedIds.Count} 件も破棄しました。"
                           : "")
                       + (discardFailures.Count > 0
                           ? $" 破棄の書き戻しは {discardFailures.Count} 件失敗しました（{string.Join("; ", discardFailures)}）。"
                           : "")
                       + (gateHeld ? "" : " 本道の取り込みが長く掴んでいたため、門を待たずに止めました。");
            RaiseUpdated();
            return new StopOutcome(text, JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["generation"] = report.Generation,
                ["folded"] = report.Folded,
                ["cancelledRunningIds"] = report.CancelledRunningIds,
                ["discardedQueuedIds"] = report.DiscardedQueuedIds,
                ["discardedApprovalAndPendingIds"] = discardedIds,
                ["notFoldedIds"] = report.NotFoldedIds,
                ["logTails"] = ScopedLogs(report.LogTails),
                ["relayAttempted"] = report.RelayAttempted,
                ["relayFailures"] = report.RelayFailures
                    .Select(f => new Dictionary<string, object?> { ["id"] = f.ExecutionId, ["error"] = f.Error })
                    .ToList(),
                ["discardFailures"] = discardFailures,
            }), report.FullySucceeded && discardFailures.Count == 0);
        }
        finally
        {
            if (gateHeld) _intakeGate.Release();
        }
    }

    /// <summary>
    /// まだ取り込んでいない中継の pending を破棄する。
    /// pending は1ページ50件で、破棄を書くたびに次の分が1ページ目へ来るので、
    /// 新しく見つかる分が無くなるまで回す。取り込み済み（seen）は
    /// エンジンが処理しているので触らない。書き戻しに失敗した分は
    /// pending のまま残るが、seen には入っているためこのプロセスでは走らない。
    /// 後継が拾う可能性は残るので、失敗は報告にそのまま出す。
    /// </summary>
    async Task<(List<string> Ids, List<string> Failures)> DiscardPendingAsync(DateTime cutoffUtc)
    {
        var ids = new List<string>();
        var failures = new List<string>();
        var batch = new List<string>();
        for (var round = 0; round < 20; round++)
        {
            if (batch.Count > 0)
            {
                ids.AddRange(batch);
                await WriteDiscardedAsync(batch, failures);
                batch = new List<string>();
            }

            JsonArray? items;
            try
            {
                var node = await EmergencyRequestAsync(HttpMethod.Get,
                    $"/api/collections/{CommandsCollection}/records?page=1&perPage=50"
                    + "&filter=" + Uri.EscapeDataString("status = \"pending\"")
                    + "&sort=" + Uri.EscapeDataString("created"), null, CancellationToken.None);
                items = node?["items"] as JsonArray;
            }
            catch (Exception ex)
            {
                failures.Add("未取り込みの確認: " + ex.Message);
                break;
            }

            if (items is null || items.Count == 0) break;
            foreach (var item in items)
            {
                var id = NodeString(item, "id");
                var created = NodeDate(item, "created") ?? cutoffUtc;
                if (id is null || created > cutoffUtc) continue;
                if (TryMarkSeen(id)) batch.Add(id);
            }

            if (batch.Count == 0) break;
        }

        return (ids, failures);
    }

    async Task WriteDiscardedAsync(List<string> batch, List<string> failures)
    {
        await Task.WhenAll(batch.Select(async id =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await WriteRecordGatedAsync(id, () => EmergencyRequestAsync(HttpMethod.Patch,
                    $"/api/collections/{CommandsCollection}/records/{id}",
                    new Dictionary<string, object?>
                    {
                        ["status"] = "discarded",
                        ["stderr"] = "緊急停止のため実行せず破棄しました。必要なら送り直してください",
                        ["exit_code"] = -1,
                    }, cts.Token), isFinal: true, cts.Token);
            }
            catch (Exception ex)
            {
                lock (failures) failures.Add($"{id}: {ex.Message}");
            }
        }));
    }

    /// <summary>
    /// 非常用の再起動。必ず通常権限で戻り、UAC を出して人を待つ形にはしない。
    /// 管理者モード中だった場合はモードが終了し、必要なら本人が改めて開始する。
    /// 結果を書いてから終了する。後継はミューテックスを15秒待つので、
    /// 書き戻しは1回だけ試して長く引っ張らない。
    /// </summary>
    async Task RestartActionAsync(string id, EmergencyPayload payload, CancellationToken token)
    {
        if (!TryLatchRestart(RestartTarget.ToNormal))
        {
            await FinishEmergencyAsync(id, "failed", "",
                "既に再起動の処理中です。ハートビートが戻るのを待ってください", -1, null, token);
            return;
        }

        try
        {
            await MarkEmergencyRunningAsync(id, token);
        }
        catch
        {
            // ラッチを掴んだまま落ちると、この後ずっと取り込みが閉じたままになる
            ReleaseRestartLatch(RestartTarget.ToNormal);
            throw;
        }

        var wasAdmin = AdminMode;
        // 未取り込みは後継に持ち越さない。画面の変わった後で古い
        // クリックやシェルが走るのは、再起動で戻した意味を無くす
        var (discardedIds, discardFailures) = await DiscardPendingAsync(DateTime.UtcNow);
        // 管理者モードはプロセスの権限そのものなので、通常権限の後継で自動的に終わる
        var report = await RestartCoreAsync(RestartTarget.ToNormal, new RestartOptions
        {
            Emergency = payload.StopOptions(),
            ProceedEvenIfNotFolded = payload.ProceedEvenIfNotFolded ?? true,
        });
        var text = (report.RestartInvoked
                       ? "通常権限で再起動します。ハートビートが戻るまで待ってください。"
                       : "再起動できませんでした: " + (report.Error ?? "理由不明") + "。")
                   + " " + report.Stop.Summary()
                   + (discardedIds.Count > 0 ? $" 未取り込みの {discardedIds.Count} 件も破棄しました。" : "")
                   + (wasAdmin ? " 管理者モードは終了しました。必要なら本人が改めて開始してください。" : "");
        AddLine("result", text, "非常用の再起動");
        try
        {
            await FinishEmergencyAsync(id, report.RestartInvoked ? "done" : "failed", text, "",
                report.RestartInvoked ? 0 : -1,
                JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["restartInvoked"] = report.RestartInvoked,
                    ["folded"] = report.Stop.Folded,
                    ["notFoldedIds"] = report.Stop.NotFoldedIds,
                    ["logTails"] = ScopedLogs(report.Stop.LogTails),
                    ["discardedApprovalAndPendingIds"] = discardedIds,
                    ["discardFailures"] = discardFailures,
                    ["wasAdminMode"] = wasAdmin,
                }), CancellationToken.None);
        }
        catch
        {
            // 書けなくても再起動は進める。ここで止まると復旧手段が無くなる
        }

        if (report.RestartInvoked) ScheduleShutdown();
    }

    /// <summary>
    /// エンジンが緊急停止の結果を書く口。非常用の接続を使い、失敗は例外で返す。
    /// 畳めなかった分は running のままにして、その旨だけ result に書く。
    /// 止まっていないものを止まったと書かないためで、畳んだ時点で通常の
    /// 完了の書き戻しが最終状態に上書きする。
    /// </summary>
    sealed class EmergencyRelayAdapter(BridgeService bridge) : IEmergencyRelay
    {
        public Task ReportAsync(EmergencyRelayItem item, CancellationToken cancellationToken) =>
            bridge.WriteRecordGatedAsync(item.ExecutionId, async () =>
            {
                if (bridge.IsFinalWritten(item.ExecutionId)) return;
                var payload = new Dictionary<string, object?>
                {
                    ["result"] = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["job"] = item.IsJob,
                        ["emergencyStopFolded"] = item.Folded,
                        ["logTail"] = bridge.ScopedLog(item.LogTail),
                    }),
                };
                if (item.Folded)
                {
                    payload["status"] = RecordStatus(item.Status);
                    payload["stderr"] = item.Status == ExecutionStatus.Discarded
                        ? "緊急停止のため実行せず破棄しました。必要なら送り直してください"
                        : "緊急停止で止めました";
                    payload["exit_code"] = -1;
                }

                await bridge.EmergencyRequestAsync(HttpMethod.Patch,
                    $"/api/collections/{CommandsCollection}/records/{item.ExecutionId}",
                    payload, cancellationToken);
            }, token: cancellationToken);
    }

    /// <summary>
    /// 非常用レコードの payload（JSON）。対象と上限だけを持つ。
    ///   id（log / job_cancel）、maxChars（log、既定 4000）
    ///   foldGraceSec（既定 10秒）、waitIndefinitely、relayTimeoutSec（既定 5秒）
    ///   proceedEvenIfNotFolded（restart、既定 true）
    ///   validForSec（既定 300秒。0 で無制限）
    /// </summary>
    sealed class EmergencyPayload
    {
        public string? Id { get; private init; }
        public int MaxChars { get; private init; } = 4000;
        public TimeSpan? FoldGrace { get; private init; }
        public bool WaitIndefinitely { get; private init; }
        public TimeSpan? RelayTimeout { get; private init; }
        public bool? ProceedEvenIfNotFolded { get; private init; }
        public TimeSpan? ValidFor { get; private init; }
        public bool ValidForSpecified { get; private init; }
        public string? Error { get; private init; }

        public EmergencyStopOptions StopOptions() => new()
        {
            FoldGrace = FoldGrace,
            WaitIndefinitely = WaitIndefinitely,
            RelayTimeout = RelayTimeout,
        };

        public static EmergencyPayload Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new EmergencyPayload();
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (Exception ex)
            {
                return new EmergencyPayload { Error = "payload の JSON 解析に失敗しました: " + ex.Message };
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return new EmergencyPayload { Error = "payload は JSON オブジェクトで指定してください" };
                string? Text(string name) => root.EnumerateObject()
                    .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                                         && p.Value.ValueKind == JsonValueKind.String)
                    .Value is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
                double? Number(string name)
                {
                    foreach (var p in root.EnumerateObject())
                    {
                        if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                            && p.Value.ValueKind == JsonValueKind.Number
                            && p.Value.TryGetDouble(out var n))
                            return n;
                    }

                    return null;
                }

                bool? Flag(string name)
                {
                    foreach (var p in root.EnumerateObject())
                    {
                        if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                            && p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            return p.Value.GetBoolean();
                    }

                    return null;
                }

                TimeSpan? Seconds(string name) =>
                    Number(name) is { } n && n > 0 ? TimeSpan.FromSeconds(n) : null;

                var maxChars = Number("maxChars");
                return new EmergencyPayload
                {
                    Id = Text("id"),
                    MaxChars = maxChars is { } m && m > 0 ? (int)m : 4000,
                    FoldGrace = Seconds("foldGraceSec"),
                    WaitIndefinitely = Flag("waitIndefinitely") ?? false,
                    RelayTimeout = Seconds("relayTimeoutSec"),
                    ProceedEvenIfNotFolded = Flag("proceedEvenIfNotFolded"),
                    ValidFor = Seconds("validForSec"),
                    ValidForSpecified = Number("validForSec") is not null,
                };
            }
        }
    }
}
