namespace WakeMuse.BridgeEngine;

/// <summary>
/// ブリッジ操作エンジンの公開型。
///
/// 方針: アプリ側で制約はかけない。レーン・優先度・期限・同時実行数は命令を送る側が
/// その都度指定でき、指定が無ければ無難な既定値を使う。本道に強制期限は無く、
/// 勝手に殺す処理も入っていない（期限は送る側が付けたときだけ効く）。
/// 非常用（状態確認・緊急停止・ログ確認・再起動）だけは待ち時間に上限を持ち、
/// 畳めなかった分・中継へ書けなかった分を結果にそのまま出す。
/// </summary>
public enum ExecutionStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    /// <summary>送る側が付けた実行期限で中身まで止めた</summary>
    TimedOut,
    /// <summary>ジョブ打ち切り等の個別キャンセルで止めた</summary>
    Cancelled,
    /// <summary>緊急停止で止めた（実行中だった分）</summary>
    EmergencyStopped,
    /// <summary>実行されずに破棄された（緊急停止時の待機分）</summary>
    Discarded,
    /// <summary>送る側が付けた待機期限を過ぎたので実行せず落とした</summary>
    QueueTimedOut,
    /// <summary>「触ってよい範囲」の外だったので、中身に入らず断った</summary>
    Blocked,
}

public enum CancelReason
{
    None,
    Timeout,
    EmergencyStop,
    JobCancel,
    Caller,
}

/// <summary>親プロセスが終わった後も出力パイプを掴んでいる子（常駐等）の扱い。</summary>
public enum DetachedChildPolicy
{
    /// <summary>
    /// 既定。子はそのまま生かし、実行はこちらへ戻る。常駐を起こす命令は
    /// これが本来の期待動作で、結果には「パイプを掴んだ子が残っている」旨と
    /// 観測した PID を出す。
    /// </summary>
    LeaveRunning,
    /// <summary>観測済みの子孫を落としてから出力を最後まで回収する</summary>
    KillDescendants,
    /// <summary>パイプが閉じるまで待つ（子が常駐なら戻らない。送る側が明示したときだけ）</summary>
    WaitForOutput,
}

/// <summary>
/// 1件の実行要求。null の項目は Kind ごとの既定値（BridgeDefaults）に落ちる。
/// どれも上限ではなく既定値なので、送る側の指定が常に勝つ。
/// </summary>
public sealed class ExecutionRequest
{
    /// <summary>中継のレコード ID 等。null ならエンジンが採番する。同じ ID が実行中／待機中なら二重実行せず既存ハンドルを返す</summary>
    public string? Id { get; init; }
    /// <summary>shell / capture / input / uia / file 等。既定値の選択にだけ使う</summary>
    public string Kind { get; init; } = "shell";
    /// <summary>表示・ログ用の説明</summary>
    public string? Purpose { get; init; }
    /// <summary>同時実行を数える単位。null なら Kind 既定（shell/capture/gui/file/jobs）</summary>
    public string? Lane { get; init; }
    /// <summary>大きいほど先に拾う。同値は到着順</summary>
    public int Priority { get; init; }
    /// <summary>実行開始からの期限。null＝無制限（本道の既定）。付けた場合は記録だけでなく中身まで止める</summary>
    public TimeSpan? Timeout { get; init; }
    /// <summary>待機の期限。null＝無制限。過ぎたら実行せず QueueTimedOut で落とす</summary>
    public TimeSpan? QueueTimeout { get; init; }
    /// <summary>
    /// この命令が走り出してよい「同じレーンの同時実行数」の上限。
    /// 命令ごとの値なので、既定で直列のレーンでも送る側が 4 と言えばその命令は並行で走る。
    /// </summary>
    public int? MaxConcurrent { get; init; }
    /// <summary>true なら同じレーンが空のときだけ走り、走っている間は他を走らせない（input の既定）</summary>
    public bool? Exclusive { get; init; }
    /// <summary>
    /// この命令が何に触るかの申告。範囲がオンのときだけ、実行の直前に
    /// エンジンが呼ぶ（待機中に窓の並びが変わっても、今の相手で判定する
    /// ためだ）。申告が無い命令は範囲がオンの間は断る。新しい経路を
    /// 足して申告を忘れた場合に、黙って通らないようにするためになる。
    /// </summary>
    public Func<AccessSubject?>? DescribeAccess { get; init; }
}

/// <summary>Kind ごとの無難な既定値。制約ではないので、要求側の指定でいつでも上書きできる。</summary>
public static class BridgeDefaults
{
    public const int Unlimited = int.MaxValue;

    public static (string Lane, int MaxConcurrent, bool Exclusive) ForKind(string kind) =>
        kind.Trim().ToLowerInvariant() switch
        {
            // 長いシェルはジョブへ回す前提で、本道のシェルは直列が読みやすい
            "shell" => ("shell", 1, false),
            // 撮影は診断の目なので、シェルや入力の最中でも通るよう別レーン
            "capture" => ("capture", 1, false),
            // 入力操作はマウス・キーを奪い合うので排他
            "input" => ("gui", 1, true),
            "uia" => ("gui", 1, false),
            "file" => ("file", 1, false),
            "job" => ("jobs", Unlimited, false),
            // 音声動詞は短く、シェル・撮影・GUI のどれとも競合させない。
            // レーンが別なので長いジョブの後ろに並ばず、GUI の排他にも
            // 当たらないから入力シナリオの最中でも「止めて」が通る
            "verb" => ("verb", 4, false),
            var other => (other.Length == 0 ? "shell" : other, 1, false),
        };
}

public sealed class EngineOptions
{
    /// <summary>終わった実行をログ照会用に何件残すか</summary>
    public int FinishedRetention { get; init; } = 100;
    /// <summary>実行1件のログ保持量（末尾を残す）</summary>
    public int LogBufferChars { get; init; } = 256 * 1024;
    /// <summary>緊急停止が古い実行の畳みを待つ既定の上限。畳めなければ結果に書いて戻る</summary>
    public TimeSpan DefaultEmergencyFoldGrace { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>非常用の中継書き込み1件の上限</summary>
    public TimeSpan DefaultRelayTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// 非常用の中継書き込み先。本道の接続（HttpClient・認証・ポーリング）とは
    /// 別に用意すること。本道が詰まっているときこそ非常用が要るため、
    /// 同じ接続を借りると一緒に詰まる。null なら書き込みは行わず、その旨が結果に出る。
    /// </summary>
    public IEmergencyRelay? EmergencyRelay { get; init; }
    /// <summary>
    /// 「触ってよい範囲」の今の設定。設定画面の変更が再起動なしで効く
    /// ように、値ではなく読み方を受け取る。null なら範囲は常にオフで、
    /// 申告の組み立ても含めて何もしない。
    /// </summary>
    public Func<AccessPolicy>? AccessPolicy { get; init; }
}

/// <summary>仕事の中身が返す値。中継への書き方は統合側の担当で、ここは素の結果だけ持つ。</summary>
public sealed record WorkOutcome
{
    public int ExitCode { get; init; }
    public string Stdout { get; init; } = "";
    public string Stderr { get; init; } = "";
    public byte[]? Attachment { get; init; }
    public string? AttachmentName { get; init; }
    public string? AttachmentContentType { get; init; }
    /// <summary>
    /// キャンセルを受けて畳んだ場合に true。例外を投げずに途中までの出力を
    /// 返したい仕事（プロセス実行など）はこちらで知らせる。
    /// </summary>
    public bool WasCancelled { get; init; }

    public static WorkOutcome Ok(string stdout = "") => new() { ExitCode = 0, Stdout = stdout };
    public static WorkOutcome Fail(string stderr, int exitCode = -1) =>
        new() { ExitCode = exitCode, Stderr = stderr };
}

public sealed record ExecutionResult
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Lane { get; init; }
    public required bool IsJob { get; init; }
    public required ExecutionStatus Status { get; init; }
    public int ExitCode { get; init; } = -1;
    public string Stdout { get; init; } = "";
    public string Stderr { get; init; } = "";
    public byte[]? Attachment { get; init; }
    public string? AttachmentName { get; init; }
    public string? AttachmentContentType { get; init; }
    public CancelReason CancelReason { get; init; }
    /// <summary>仕事が例外を投げた場合の要約</summary>
    public string? Error { get; init; }
    public required DateTime QueuedUtc { get; init; }
    public DateTime? StartedUtc { get; init; }
    public required DateTime FinishedUtc { get; init; }
    /// <summary>実行ログの末尾（既定で最後の 4000 文字）</summary>
    public string LogTail { get; init; } = "";
}

/// <summary>状態確認で返す1件分。実行中・待機中・終了済みのどれでも同じ形。</summary>
public sealed record ExecutionSnapshot
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Lane { get; init; }
    public string? Purpose { get; init; }
    public required bool IsJob { get; init; }
    public required ExecutionStatus Status { get; init; }
    public required int Priority { get; init; }
    public required DateTime QueuedUtc { get; init; }
    public DateTime? StartedUtc { get; init; }
    public DateTime? FinishedUtc { get; init; }
    public TimeSpan? Elapsed { get; init; }
    public string? Progress { get; init; }
    public double? ProgressPercent { get; init; }
    /// <summary>登録済みプロセスの PID（何が居座っているか分かるように）</summary>
    public IReadOnlyList<int> ProcessIds { get; init; } = Array.Empty<int>();
    public int? ExitCode { get; init; }
}

public sealed record EngineStatus
{
    /// <summary>緊急停止のたびに増える世代番号</summary>
    public required int Generation { get; init; }
    /// <summary>古い実行が畳み切っていない、または再起動中のため拾い直しを止めている</summary>
    public required bool DispatchSuspended { get; init; }
    public string? SuspendedReason { get; init; }
    public required IReadOnlyList<ExecutionSnapshot> Running { get; init; }
    public required IReadOnlyList<ExecutionSnapshot> Queued { get; init; }
    /// <summary>実行中・待機中・直近に終わったジョブ</summary>
    public required IReadOnlyList<ExecutionSnapshot> Jobs { get; init; }
    public bool IsExecuting => Running.Count > 0;
}

// ── 非常用 ───────────────────────────────────────────────────────────────────

/// <summary>緊急停止が中継へ書く1件分。</summary>
public sealed record EmergencyRelayItem
{
    public required string ExecutionId { get; init; }
    public required string Kind { get; init; }
    public required bool IsJob { get; init; }
    /// <summary>畳めた分は最終状態、畳めなかった分は Running のまま（Folded=false と併せて読む）</summary>
    public required ExecutionStatus Status { get; init; }
    public required bool Folded { get; init; }
    public string LogTail { get; init; } = "";
}

public interface IEmergencyRelay
{
    /// <summary>
    /// 緊急停止の結果1件を中継へ書く。失敗したら例外を投げること。
    /// エンジンが件数を数えて報告に入れるので、握りつぶして成功に見せない。
    /// </summary>
    Task ReportAsync(EmergencyRelayItem item, CancellationToken cancellationToken);
}

public sealed record RelayFailure(string ExecutionId, string Error);

public sealed class EmergencyStopOptions
{
    /// <summary>畳み待ちの上限。null ならエンジン既定（10秒）</summary>
    public TimeSpan? FoldGrace { get; init; }
    /// <summary>true なら畳むまで待つ（送る側が明示したときだけ）</summary>
    public bool WaitIndefinitely { get; init; }
    /// <summary>中継書き込み1件の上限。null ならエンジン既定（5秒）</summary>
    public TimeSpan? RelayTimeout { get; init; }
    public bool ReportToRelay { get; init; } = true;
    public int LogTailChars { get; init; } = 4000;
}

public sealed record EmergencyStopReport
{
    public required int Generation { get; init; }
    /// <summary>実行中だった分が全部畳んだか。false の間は拾い直しが止まったままになる</summary>
    public required bool Folded { get; init; }
    public required IReadOnlyList<string> CancelledRunningIds { get; init; }
    public required IReadOnlyList<string> DiscardedQueuedIds { get; init; }
    /// <summary>上限内に畳めなかった実行。ここが残っている限り次の命令は走らない</summary>
    public required IReadOnlyList<string> NotFoldedIds { get; init; }
    public required IReadOnlyDictionary<string, string> LogTails { get; init; }
    /// <summary>中継が設定されていたか。未設定なら書き込み自体をしていない</summary>
    public required bool RelayConfigured { get; init; }
    public required int RelayAttempted { get; init; }
    public required IReadOnlyList<RelayFailure> RelayFailures { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required DateTime FinishedUtc { get; init; }

    public int RelayFailureCount => RelayFailures.Count;
    /// <summary>畳みも中継書き込みも全部通ったときだけ true。部分失敗を成功と言わないための判定</summary>
    public bool FullySucceeded => Folded && RelayFailures.Count == 0;

    public string Summary()
    {
        var parts = new List<string>
        {
            $"実行中 {CancelledRunningIds.Count} 件を停止",
            $"待機中 {DiscardedQueuedIds.Count} 件を破棄",
        };
        if (!Folded)
            parts.Add($"畳めていない実行が {NotFoldedIds.Count} 件残っています（{string.Join(", ", NotFoldedIds)}）。"
                      + "これが終わるまで次の命令は走りません");
        if (!RelayConfigured) parts.Add("中継への書き込みは未設定のため行っていません");
        else if (RelayFailures.Count > 0)
            parts.Add($"中継への書き込みは {RelayAttempted} 件中 {RelayFailures.Count} 件失敗しました（"
                      + string.Join("; ", RelayFailures.Select(f => $"{f.ExecutionId}: {f.Error}")) + "）");
        return string.Join("。", parts) + "。";
    }
}

public sealed class RestartOptions
{
    public EmergencyStopOptions Emergency { get; init; } = new();
    /// <summary>
    /// 畳めない実行が残っていても再起動へ進むか。既定は進む。
    /// 畳めないからこそ再起動するのであって、ここで止まると復旧手段が無くなる。
    /// ただし畳めなかった旨は報告に残る。
    /// </summary>
    public bool ProceedEvenIfNotFolded { get; init; } = true;
}

public sealed record RestartReport
{
    public required EmergencyStopReport Stop { get; init; }
    public required bool RestartInvoked { get; init; }
    public string? Error { get; init; }
    public bool FullySucceeded => RestartInvoked && Error is null && Stop.FullySucceeded;
}

public sealed record JobCancelReport
{
    public required bool Found { get; init; }
    public required bool Folded { get; init; }
    public ExecutionSnapshot? Snapshot { get; init; }
    public ExecutionResult? Result { get; init; }
}
