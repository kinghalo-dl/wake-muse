using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WakeMuse.BridgeEngine;

namespace WakeMuse.Services;

/// <summary>
/// ブリッジと操作エンジンの接続部。中継レコードの指定（options）をエンジンの
/// 要求に翻訳し、kind ごとの仕事の中身を用意し、結果を中継へ書き戻す。
///
/// 境界はここに引いてある。エンジン（BridgeEngine プロジェクト）は PocketBase も
/// WPF も知らず、wake-muse へはフォルダごと移せる。このファイルのうち
/// レコードの形と書き戻しは中継が同じならそのまま使えて、アプリ側に残るのは
/// 撮影の対象ハンドルと、入力・UIA・撮影の実装（InputExecutor 等）だけになる。
///
/// 仕事はすべてバックグラウンドで走る。以前は拍（UI スレッド）の続きで動いていた
/// ため、UAC の放置や長い撮影が画面ごと止めた。画面へ触るのはクリップボードと
/// ログ表示だけで、どちらも明示的に UI スレッドへ寄せている。
/// </summary>
public sealed partial class BridgeService
{
    readonly BridgeEngine.BridgeEngine _engine;
    readonly SemaphoreSlim _intakeGate = new(1, 1);
    int _activeExecutions;

    // レコードごとの書き込みの直列化。queued → running → 最終結果は別のタスクから
    // 来るので、放っておくと速い仕事で running が最終結果の後ろに着地する。
    // 緊急停止の書き戻し（非常用の接続）も同じ門を通し、最終結果が書けた後は
    // 粗い内容で上書きしない
    readonly Dictionary<string, SemaphoreSlim> _recordGates = new(StringComparer.Ordinal);
    readonly HashSet<string> _finalWritten = new(StringComparer.Ordinal);
    readonly Queue<string> _finalOrder = new();
    readonly object _recordGatesLock = new();

    SemaphoreSlim RecordGate(string id)
    {
        lock (_recordGatesLock)
        {
            if (!_recordGates.TryGetValue(id, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _recordGates[id] = gate;
            }

            return gate;
        }
    }

    bool IsFinalWritten(string id)
    {
        lock (_recordGatesLock) return _finalWritten.Contains(id);
    }

    void MarkFinalWritten(string id)
    {
        lock (_recordGatesLock)
        {
            if (!_finalWritten.Add(id)) return;
            _finalOrder.Enqueue(id);
            // 長く動き続けるアプリなので、覚えている分には上限を付ける。
            // 落とした分の門も一緒に落とす（その ID へ書く者はもう居ない）
            while (_finalOrder.Count > 500)
            {
                var old = _finalOrder.Dequeue();
                _finalWritten.Remove(old);
                _recordGates.Remove(old);
            }
        }
    }

    /// <summary>
    /// レコードへの書き込みを1件ずつ順番に通す。門の取得は呼び出しの中で始まるので、
    /// 呼び出した順がそのまま着地の順になる。最終結果が書けた後の途中経過は捨てる。
    /// </summary>
    async Task WriteRecordGatedAsync(string id, Func<Task> write, bool isFinal = false,
        CancellationToken token = default)
    {
        var gate = RecordGate(id);
        // 非常用は門の待ちにも上限が要る。本道の最終結果が再試行で門を掴んでいる
        // 間に、緊急停止の報告まで一緒に待たされないようにするため
        await gate.WaitAsync(token);
        try
        {
            if (!isFinal && IsFinalWritten(id)) return;
            await write();
            if (isFinal) MarkFinalWritten(id);
        }
        finally { gate.Release(); }
    }

    // ── エンジンへの投入と完了の書き戻し ─────────────────────────────────────

    void SubmitToEngine(MuseCommand cmd, BridgeCommandOptions options)
    {
        // queued は投入より先に門へ入れる。エンジンは投入の中で拾うかどうかを
        // 決めるので、後に書くと running より後ろに着地し得る
        _ = WriteRecordGatedAsync(cmd.Id, () => RequestAsync(HttpMethod.Patch,
            $"/api/collections/{CommandsCollection}/records/{cmd.Id}",
            new Dictionary<string, object?> { ["status"] = "queued" }));

        var request = options.ToRequest(cmd, () => DescribeAccess(cmd));
        Interlocked.Increment(ref _activeExecutions);
        Task<ExecutionResult> completion;
        try
        {
            completion = options.Job
                ? _engine.StartJob(request, ctx => RunWorkAsync(cmd, options, ctx)).Completion
                : _engine.Submit(request, ctx => RunWorkAsync(cmd, options, ctx)).Completion;
        }
        catch (Exception ex)
        {
            Interlocked.Decrement(ref _activeExecutions);
            FinishWithoutRunning(cmd, "failed", "エンジンへ投入できませんでした: " + ex.Message);
            return;
        }

        RaiseUpdated();
        _ = WatchCompletionAsync(cmd, options, completion);
    }

    async Task WatchCompletionAsync(MuseCommand cmd, BridgeCommandOptions options,
        Task<ExecutionResult> completion)
    {
        ExecutionResult result;
        try
        {
            result = await completion;
        }
        catch (Exception ex)
        {
            // エンジンは仕事の例外を結果に畳むので、ここへ来るのはエンジン側の事故だけ
            Interlocked.Decrement(ref _activeExecutions);
            FinishWithoutRunning(cmd, "failed", "実行の完了を受け取れませんでした: " + ex.Message);
            RaiseUpdated();
            return;
        }

        // 読めない payload と知らない動詞だけは、動詞の失敗ではなく命令自体の失敗
        var status = VerbWasFatal(options) && result.Status == ExecutionStatus.Completed
            ? "failed" : RecordStatus(result.Status);
        var stdout = Truncate(result.Stdout);
        var stderr = Truncate(result.Stderr);
        var meta = ResultMeta(result, options);
        var written = false;
        await WriteRecordGatedAsync(cmd.Id, async () =>
        {
            // 結果は送る側が待っている本命なので、中継の瞬断で1回で諦めない。
            // それでも書けなければ、非常用の状態確認とログ確認に直近100件が残る
            foreach (var delay in new[] { 0, 2, 5, 15 })
            {
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay));
                try
                {
                    written = result.Attachment is not null
                        ? await UploadResultAsync(cmd, status, stdout, stderr, result.ExitCode,
                            result.Attachment, result.AttachmentName ?? $"capture-{cmd.Id}.png",
                            result.AttachmentContentType ?? "image/png", meta)
                        : await RequestAsync(HttpMethod.Patch,
                            $"/api/collections/{CommandsCollection}/records/{cmd.Id}",
                            new Dictionary<string, object?>
                            {
                                ["status"] = status,
                                ["stdout"] = stdout,
                                ["stderr"] = stderr,
                                ["exit_code"] = result.ExitCode,
                                ["result"] = meta,
                            }) is not null;
                }
                catch
                {
                    written = false;
                }

                if (written) break;
            }
        }, isFinal: true);

        Interlocked.Decrement(ref _activeExecutions);
        var body = new StringBuilder();
        if (stdout.Length > 0) body.Append(stdout);
        if (stderr.Length > 0)
        {
            if (body.Length > 0) body.Append('\n');
            body.Append(stderr);
        }

        if (body.Length == 0) body.Append("（出力なし）");
        if (!written)
            body.Append("\n（中継へ結果を書けませんでした。非常用のログ確認には残っています）");
        AddLine("result", body.ToString(),
            $"{StatusLabel(status)}  終了コード {result.ExitCode}  " + FirstLine(DescribeCommand(cmd)));
        RaiseUpdated();
    }

    static string RecordStatus(ExecutionStatus status) => status switch
    {
        ExecutionStatus.Completed => "done",
        ExecutionStatus.TimedOut => "timed_out",
        ExecutionStatus.Cancelled => "cancelled",
        ExecutionStatus.EmergencyStopped => "emergency_stopped",
        ExecutionStatus.Discarded => "discarded",
        ExecutionStatus.QueueTimedOut => "queue_timed_out",
        ExecutionStatus.Blocked => "blocked",
        ExecutionStatus.Queued => "queued",
        ExecutionStatus.Running => "running",
        _ => "failed",
    };

    /// <summary>
    /// レコードの result（JSON）。stdout / stderr は人の読む形のままにして、
    /// 機械が読む分（レーン・時刻・止まった理由・ログ末尾）はこちらに置く。
    /// ジョブが止められたときもログ末尾が同じレコードで読めるようにするためで、
    /// 止めた直後の状態が一番原因に近い。
    /// </summary>
    string ResultMeta(ExecutionResult result, BridgeCommandOptions options) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["lane"] = result.Lane,
            ["job"] = result.IsJob,
            ["cancelReason"] = result.CancelReason == CancelReason.None
                ? null : result.CancelReason.ToString(),
            ["error"] = result.Error,
            ["note"] = options.Note,
            ["queuedUtc"] = FormatPbDate(result.QueuedUtc),
            ["startedUtc"] = result.StartedUtc is { } s ? FormatPbDate(s) : null,
            ["finishedUtc"] = FormatPbDate(result.FinishedUtc),
            ["logTail"] = ScopedLog(result.LogTail),
            // 音声動詞の構造化された結果。stdout は人の読む1行だけにしてある
            ["verb_result"] = options.VerbResult,
        });

    // ── 仕事の中身 ───────────────────────────────────────────────────────────

    async Task<WorkOutcome> RunWorkAsync(MuseCommand cmd, BridgeCommandOptions options, WorkContext ctx)
    {
        _ = WriteRecordGatedAsync(cmd.Id, () => RequestAsync(HttpMethod.Patch,
            $"/api/collections/{CommandsCollection}/records/{cmd.Id}",
            new Dictionary<string, object?> { ["status"] = "running" }));
        RaiseUpdated();
        try
        {
            // 拾われた直後に打ち切られていたら、中身には入らない。入力のように
            // 途中で止められない仕事でも、始めないことだけはここで保証できる
            ctx.ThrowIfCancelled();
            return cmd.Kind switch
            {
                "capture" => CaptureWork(cmd, ctx),
                "input" => await InputWorkAsync(cmd, ctx),
                "uia" => await UiaWorkAsync(cmd, ctx),
                "file" => await DeliverFileAsync(cmd, ctx),
                "verb" => await VerbWorkAsync(cmd, options, ctx),
                _ => await ShellWorkAsync(cmd, options, ctx),
            };
        }
        catch (OperationCanceledException) when (ctx.IsCancellationRequested)
        {
            return new WorkOutcome
            {
                ExitCode = -1,
                Stderr = CancelledText(ctx),
                WasCancelled = true,
            };
        }
        catch (Exception ex)
        {
            return WorkOutcome.Fail(ex.Message);
        }
    }

    static string CancelledText(WorkContext ctx) => ctx.CancelReason switch
    {
        CancelReason.Timeout => "送る側が付けた実行期限で止めました",
        CancelReason.EmergencyStop => "緊急停止で止めました",
        CancelReason.JobCancel => "ジョブの打ち切りで止めました",
        _ => "打ち切りで止めました",
    };

    WorkOutcome CaptureWork(MuseCommand cmd, WorkContext ctx)
    {
        // 撮影・入力・UIA は今回手を入れていない既存実装のままで、取り消しを
        // 受け取る口が無い。撮影は短い同期処理なので、緊急停止と重なっても
        // その1枚を撮り終えてから畳む（数百ミリ秒の話で、詰まりにはならない）
        var request = ParseCaptureRequest(cmd.Payload);
        var shot = ScreenCaptureService.Capture(request.Target, _shellHandle, request.Rect,
            request.MaxWidth, request.Format);
        return new WorkOutcome
        {
            ExitCode = 0,
            Stdout = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["origin"] = new[] { shot.Bounds.X, shot.Bounds.Y },
                ["rect"] = new[] { shot.Bounds.X, shot.Bounds.Y, shot.Bounds.Width, shot.Bounds.Height },
                ["width"] = shot.Width, ["height"] = shot.Height,
                ["monitor"] = VoiceRuntime.Services.Monitors()
                    .FirstOrDefault(m => m.Rect.X == shot.Bounds.X && m.Rect.Y == shot.Bounds.Y
                        && m.Rect.Width == shot.Bounds.Width && m.Rect.Height == shot.Bounds.Height)?.Key,
            }),
            Attachment = shot.Bytes,
            AttachmentName = $"capture-{cmd.Id}.{shot.Extension}",
            AttachmentContentType = shot.ContentType,
            Stderr = UnstoppableNote(ctx, ""),
        };
    }

    /// <summary>
    /// 取り消しを見ない仕事（撮影・入力・UIA）が、打ち切りを受けた後も最後まで
    /// 走ったことの断り。仕事自体は完了しているので状態は正直に完了のままにして、
    /// 「止めたはずなのに動いた」理由だけをレコードに残す。
    /// </summary>
    static string UnstoppableNote(WorkContext ctx, string stderr) =>
        ctx.IsCancellationRequested
            ? JoinLines(stderr, CancelledText(ctx)
                                + "が、この種類の仕事は途中で止める口が無いため、最後まで実行されました")
            : stderr;

    /// <summary>
    /// 入力シナリオ。InputExecutor には今回手を入れていないので、シナリオの中へ
    /// 取り消しは届かない。waitTitle のような条件待ちの最中に緊急停止が来ても、
    /// そのシナリオは終わるまで流れる。エンジンはこれを「畳めていない実行」と
    /// して報告に書き、畳むまで拾い直しを止める。古い入力と新しい命令が並行する
    /// 形にはならない代わり、撮影も含めて次の命令は入力が終わるまで待つ。
    /// 待てないときの手は非常用の再起動で、畳めていなくても進む既定にしてある。
    /// </summary>
    async Task<WorkOutcome> InputWorkAsync(MuseCommand cmd, WorkContext ctx)
    {
        var result = await InputExecutor.ExecuteAsync(cmd.Payload, request =>
        {
            var shot = ScreenCaptureService.Capture(request.Target, _shellHandle, null,
                request.MaxWidth, request.Format);
            return (shot.Bytes, shot.Width, shot.Height);
        });
        return new WorkOutcome
        {
            ExitCode = result.ExitCode,
            Stdout = result.Stdout,
            Stderr = UnstoppableNote(ctx, result.Stderr),
            Attachment = result.Attachment,
            AttachmentName = result.Attachment is null ? null : result.AttachmentName,
            AttachmentContentType = result.AttachmentName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : "image/png",
        };
    }

    static async Task<WorkOutcome> UiaWorkAsync(MuseCommand cmd, WorkContext ctx)
    {
        // UIA の走査も既存実装のまま。深さと要素数に上限があるので長くはならないが、
        // 応答しないアプリの要素に当たると、その1回の呼び出しが返るまで畳まない
        var (exitCode, stdout, stderr) = await UiAutomationService.ExecuteAsync(cmd.Payload);
        return new WorkOutcome
        {
            ExitCode = exitCode,
            Stdout = stdout,
            Stderr = UnstoppableNote(ctx, stderr),
        };
    }

    async Task<WorkOutcome> ShellWorkAsync(MuseCommand cmd, BridgeCommandOptions options, WorkContext ctx)
    {
        // 昇格済みプロセス（管理者モード中など）では子も昇格を引き継ぐため、
        // elevate 指定でも runas せず通常実行で出力を回収する
        if (cmd.Elevate && !IsCurrentProcessElevated)
            return await RunElevatedAsync(cmd, ctx);

        // PowerShell 5.1 はリダイレクト時に [Console]::OutputEncoding（既定は OEM
        // コードページ、日本語環境では cp932）で書き出すため、そのままだと UTF-8 で
        // 読む側が文字化けする。コマンド本文の先頭で出力エンコーディングを UTF-8 に
        // 切り替える（本文自体は変更しない）
        var result = await ctx.RunProcessAsync(new ProcessSpec
        {
            FileName = "powershell.exe",
            Arguments = new[]
            {
                "-NoProfile", "-NonInteractive", "-Command",
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " + cmd.Command,
            },
            WorkingDirectory = cmd.Cwd,
            OutputEncoding = Encoding.UTF8,
            ChildPolicy = options.ChildPolicy,
            OutputDrainGrace = options.OutputDrainGrace,
        });
        options.Note = result.OutputPipeHeldByDescendant ? result.Note() : null;
        var stderr = result.Stderr;
        if (result.WasCancelled)
            stderr = JoinLines(stderr, CancelledText(ctx) + (result.SurvivingDescendants.Count == 0
                ? "（プロセスツリーごと終了しました。子孫の生存確認済み）"
                : $"。ただし子プロセス PID {string.Join(", ", result.SurvivingDescendants)} がそのまま動いています"));
        else if (result.OutputPipeHeldByDescendant)
            stderr = JoinLines(stderr, result.Note());
        if (result.StdoutTruncated || result.StderrTruncated)
            stderr = JoinLines(stderr, "出力が長かったため、保持したのは末尾だけです");
        return new WorkOutcome
        {
            ExitCode = result.ExitCode,
            Stdout = result.Stdout,
            Stderr = stderr,
            WasCancelled = result.WasCancelled,
        };
    }

    static string JoinLines(string head, string tail) =>
        head.Length == 0 ? tail : head.TrimEnd('\n') + "\n" + tail;

    /// <summary>
    /// 昇格実行（runas）。出力をリダイレクトできない（UseShellExecute の制約）ので
    /// stdout は空で、成否は終了コードで判断する。ログ確認にも中身は出ない。
    ///
    /// ここだけエンジンの ProcessRunner を使わない。未昇格のアプリからは
    /// 昇格プロセスを終了させられず、そのまま待つと緊急停止が畳めないまま
    /// 拾い直しまで止まってしまう。子孫は実行中から観測し、打ち切りのときは
    /// ツリーと子孫の個別終了を試して短い猶予で生存確認まで行い、残った
    /// PID を正直に返して畳む。親の終了だけでは成功と言わない。
    /// UAC のプロンプト自体は取り消せない。放置されている間この仕事は畳まず、
    /// 本人が応答した時点で、既に打ち切られていれば起こした直後に終了を試す。
    /// </summary>
    static async Task<WorkOutcome> RunElevatedAsync(MuseCommand cmd, WorkContext ctx)
    {
        ctx.ThrowIfCancelled();
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = true,
            Verb = "runas",
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(cmd.Command);
        if (!string.IsNullOrWhiteSpace(cmd.Cwd) && Directory.Exists(cmd.Cwd))
            psi.WorkingDirectory = cmd.Cwd;

        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start(); // UAC の応答待ちはここで止まる。バックグラウンドなので画面は止まらない
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // ERROR_CANCELLED (1223) = UAC でキャンセルされた
            proc.Dispose();
            return WorkOutcome.Fail("管理者への昇格がキャンセルされました: " + ex.Message);
        }

        var pid = proc.Id;
        ctx.LogLine($"昇格プロセスを起動しました（PID {pid}）。昇格実行の出力は回収できません");
        // 子孫は実行中から観測する。送る側とアプリの二重ラップで
        // PowerShell が入れ子になるため、親だけ見ていると内側が孤児で
        // 残っても「止まった」ことになってしまう（2026-12-19 実機）。
        ctx.NoteProcessId(pid);
        using var tree = new TrackedProcessTree(proc);
        using var registration = ctx.RegisterStopAction(tree.BeginStop);
        if (ctx.IsCancellationRequested)
            ctx.LogLine("UAC の応答を待っている間に打ち切られていたため、終了を試します");

        var exited = proc.WaitForExitAsync();
        var cancelled = Task.Delay(Timeout.Infinite, ctx.Token);
        if (await Task.WhenAny(exited, cancelled) == exited && !ctx.IsCancellationRequested)
        {
            var code = proc.ExitCode;
            proc.Dispose();
            return new WorkOutcome { ExitCode = code };
        }

        // 親の終了では成功と言わない。ツリー終了と子孫の個別終了を試してから、
        // 親と観測済み子孫の生存を確認し、残った PID はそのまま結果に出す。
        var stop = await tree.StopAndVerifyAsync(TimeSpan.FromSeconds(2));
        ctx.LogLine(stop.Note());
        if (stop.RootExited) proc.Dispose();
        return new WorkOutcome
        {
            ExitCode = -1,
            Stderr = CancelledText(ctx) + "。" + stop.Note(),
            WasCancelled = true,
        };
    }

    /// <summary>
    /// kind=file 用。コマンドレコードの attachment をダウンロードして、
    /// payload の path（絶対パス）へ保存する。ファイルを PC へ渡す正式ルート。
    /// 書き込みは一時ファイル経由で、打ち切りと確定が直列化される。
    /// 「止めたはずなのに裏で書き終えていた」と半端なファイルの両方が出ない。
    /// </summary>
    async Task<WorkOutcome> DeliverFileAsync(MuseCommand cmd, WorkContext ctx)
    {
        string? path = null;
        if (!string.IsNullOrWhiteSpace(cmd.Payload))
        {
            try
            {
                using var doc = JsonDocument.Parse(cmd.Payload);
                path = GetString(doc.RootElement, "path");
            }
            catch
            {
                return WorkOutcome.Fail("file の payload の JSON 解析に失敗しました");
            }
        }

        if (string.IsNullOrWhiteSpace(path)) return WorkOutcome.Fail("file の payload に path がありません");
        // アプリは作業フォルダを知らない。相対パスは解決できないので断る
        if (!Path.IsPathFullyQualified(path))
            return WorkOutcome.Fail($"bad_args: file の path は絶対パスで指定してください: {path}");
        if (string.IsNullOrWhiteSpace(cmd.Attachment)) return WorkOutcome.Fail("添付ファイルがありません");
        if (_config is null) return WorkOutcome.Fail("未設定です");

        // protected なファイルは Authorization ヘッダだけでは取れない（404）。
        // 短命のファイルトークンを先に取って ?token= で渡すのが PocketBase の作法
        var fileToken = NodeString(await RequestAsync(HttpMethod.Post, "/api/files/token",
            new Dictionary<string, object?>()), "token");
        using var req = new HttpRequestMessage(HttpMethod.Get,
            _config.Url + $"/api/files/{CommandsCollection}/{cmd.Id}/{cmd.Attachment}"
            + (string.IsNullOrEmpty(fileToken) ? "" : "?token=" + Uri.EscapeDataString(fileToken)));
        if (_token is not null)
            req.Headers.TryAddWithoutValidation("Authorization", _token);
        // ヘッダまでで返してもらう。本文の読み取りまで HttpClient の20秒に縛られると、
        // 大きいファイルが回線次第で落ちる。期限を付けたい場合は送る側が timeoutSec で付ける
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.Token);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            _token = null;
        if (!res.IsSuccessStatusCode)
            return WorkOutcome.Fail($"添付の取得に失敗しました ({(int)res.StatusCode})");
        await using var stream = await res.Content.ReadAsStreamAsync(ctx.Token);
        var bytes = await CancellableFileWriter.WriteAsync(ctx, path, stream);
        return WorkOutcome.Ok($"保存しました: {path} ({bytes} bytes)");
    }

    /// <summary>添付つきの結果を multipart で返す。書けたかどうかを返す（再試行の判定用）。</summary>
    async Task<bool> UploadResultAsync(MuseCommand cmd, string status, string stdout, string stderr,
        int exitCode, byte[] fileBytes, string fileName, string contentType, string meta)
    {
        if (_config is null) return false;
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(status), "status");
        form.Add(new StringContent(stdout), "stdout");
        form.Add(new StringContent(stderr), "stderr");
        form.Add(new StringContent(exitCode.ToString(CultureInfo.InvariantCulture)), "exit_code");
        form.Add(new StringContent(meta), "result");
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(fileContent, "attachment", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Patch,
            _config.Url + $"/api/collections/{CommandsCollection}/records/{cmd.Id}");
        if (_token is not null)
            req.Headers.TryAddWithoutValidation("Authorization", _token);
        req.Content = form;
        using var res = await _http.SendAsync(req);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            _token = null;
        return res.IsSuccessStatusCode;
    }
}

/// <summary>
/// レコードの options（JSON 文字列）と、動詞 payload の meta。期限・優先度・同時実行は送る側が指定する
/// という方針の受け口で、ここにある既定値は上限ではない。
///
/// 期限の書き方は3通りを区別する。書かなければ既定値、0 と書けば無制限、
/// 正の数ならその秒数。本道の既定はどれも無制限なので、普通は書かないか
/// 正の数を書くかで足りる。0 が要るのは、既定で期限のある非常用くらいになる。
///
///   job              true でバックグラウンドジョブ（jobs レーン、同時実行無制限）
///   lane             同時実行を数える単位の上書き
///   priority         大きいほど先に拾う。同値は到着順（既定 0）
///   maxConcurrent    この命令が走り出してよい同じレーンの同時実行数
///   exclusive        true でレーンが空のときだけ走り、走っている間は他を走らせない
///   timeoutSec       実行開始からの期限。記録だけでなく中身まで止める
///   queueTimeoutSec  待機の期限。過ぎたら実行せず queue_timed_out で落とす
///   approvalTimeoutSec 承認待ちの期限
///   validForSec      レコード作成からの有効期限。拾った時点で過ぎていれば expired
///   childPolicy      "leave"（既定）/ "kill" / "wait"。出力パイプを掴んだ子の扱い
///   outputDrainGraceSec 親の終了後、パイプが閉じるのを待つ上限（既定 1秒）
/// </summary>
public sealed class BridgeCommandOptions
{
    public bool Job { get; private init; }
    public string? Lane { get; private init; }
    public int Priority { get; private init; }
    public int? MaxConcurrent { get; private init; }
    public bool? Exclusive { get; private init; }
    public TimeSpan? Timeout { get; private init; }
    public TimeSpan? QueueTimeout { get; private init; }
    public TimeSpan? ApprovalTimeout { get; private init; }
    public TimeSpan? ValidFor { get; private init; }
    public DetachedChildPolicy ChildPolicy { get; private init; } = DetachedChildPolicy.LeaveRunning;
    public TimeSpan OutputDrainGrace { get; private init; } = TimeSpan.FromSeconds(1);
    /// <summary>読めなかった理由。ある場合は命令を実行しない。</summary>
    public string? Error { get; private init; }
    /// <summary>仕事の途中で分かった一言（常駐が残っている等）。result へ載せる。</summary>
    internal string? Note { get; set; }
    /// <summary>kind="verb" の構造化された結果。result の verb_result へ載せる。</summary>
    internal Dictionary<string, object?>? VerbResult { get; set; }

    public static BridgeCommandOptions Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new BridgeCommandOptions();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (Exception ex)
        {
            return new BridgeCommandOptions { Error = "options の JSON 解析に失敗しました: " + ex.Message };
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new BridgeCommandOptions { Error = "options は JSON オブジェクトで指定してください" };
            var childPolicy = Text(root, "childPolicy")?.Trim().ToLowerInvariant() switch
            {
                null or "leave" => DetachedChildPolicy.LeaveRunning,
                "kill" => DetachedChildPolicy.KillDescendants,
                "wait" => DetachedChildPolicy.WaitForOutput,
                var other => (DetachedChildPolicy?)null,
            };
            if (childPolicy is null)
                return new BridgeCommandOptions
                {
                    Error = $"childPolicy は leave / kill / wait のどれかで指定してください: {Text(root, "childPolicy")}",
                };

            var lane = Text(root, "lane")?.Trim();
            return new BridgeCommandOptions
            {
                Job = Flag(root, "job") ?? false,
                Lane = string.IsNullOrEmpty(lane) ? null : lane,
                Priority = Number(root, "priority") is { } p ? (int)p : 0,
                MaxConcurrent = Number(root, "maxConcurrent") is { } m && m > 0 ? (int)m : null,
                Exclusive = Flag(root, "exclusive"),
                Timeout = Seconds(root, "timeoutSec"),
                QueueTimeout = Seconds(root, "queueTimeoutSec"),
                ApprovalTimeout = Seconds(root, "approvalTimeoutSec"),
                ValidFor = Seconds(root, "validForSec"),
                ChildPolicy = childPolicy.Value,
                OutputDrainGrace = Seconds(root, "outputDrainGraceSec") ?? TimeSpan.FromSeconds(1),
            };
        }
    }

    internal ExecutionRequest ToRequest(MuseCommand cmd, Func<AccessSubject?>? describeAccess = null)
    {
        // 入力と UIA はジョブにしても gui レーンに残す。jobs レーンへ逃がすと、
        // 本道の入力とマウスを奪い合う。送る側が lane を書けばそちらが勝つ
        var lane = Lane ?? (Job && cmd.Kind is "input" or "uia" ? "gui" : null);
        return new ExecutionRequest
        {
            Id = cmd.Id,
            Kind = cmd.Kind,
            Purpose = cmd.Purpose,
            Lane = lane,
            Priority = Priority,
            Timeout = Timeout,
            QueueTimeout = QueueTimeout,
            MaxConcurrent = MaxConcurrent,
            Exclusive = Exclusive,
            DescribeAccess = describeAccess,
        };
    }

    // camelCase（options）と snake_case（動詞の meta）の両方を読む。
    // 送る側が2つある以上、書き方を1つに強制すると片方が黙って効かなくなる
    static JsonElement? Find(JsonElement root, string name)
    {
        var snake = name switch
        {
            "maxConcurrent" => "max_concurrent", "timeoutSec" => "timeout_sec",
            "queueTimeoutSec" => "queue_timeout_sec", "validForSec" => "valid_for_sec",
            "approvalTimeoutSec" => "approval_timeout_sec",
            "childPolicy" => "child_policy", "outputDrainGraceSec" => "output_drain_grace_sec",
            _ => name,
        };
        foreach (var prop in root.EnumerateObject())
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(prop.Name, snake, StringComparison.OrdinalIgnoreCase))
                return prop.Value;
        return null;
    }

    /// <summary>
    /// options が無ければ payload の meta を読む。動詞は meta にレーンと
    /// 期限を入れて送る形が正本で（docs/verb-interface.md）、本道の他の
    /// 種別は options フィールドを使う。両方あれば options が勝つ。
    /// </summary>
    public static BridgeCommandOptions ParseWithPayloadMeta(string? optionsJson, string? payload)
    {
        if (!string.IsNullOrWhiteSpace(optionsJson)) return Parse(optionsJson);
        if (string.IsNullOrWhiteSpace(payload)) return new BridgeCommandOptions();
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("meta", out var meta)
                   && meta.ValueKind == JsonValueKind.Object
                ? Parse(meta.GetRawText()) : new BridgeCommandOptions();
        }
        catch { return new BridgeCommandOptions(); }   // payload の壊れは仕事側が failed にする
    }

    static string? Text(JsonElement root, string name) =>
        Find(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    static bool? Flag(JsonElement root, string name) =>
        Find(root, name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } value
            ? value.GetBoolean()
            : null;

    static double? Number(JsonElement root, string name) =>
        Find(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var n)
            ? n
            : null;

    /// <summary>書いていない、または 0 以下なら null（無制限、あるいは呼び出し側の既定値）。</summary>
    static TimeSpan? Seconds(JsonElement root, string name) =>
        Number(root, name) is { } n && n > 0 ? TimeSpan.FromSeconds(n) : null;
}
