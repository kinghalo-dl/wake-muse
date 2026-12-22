using System.Net.Http;
using WakeMuse.BridgeEngine;
using WakeMuse.VoiceVerbs;

namespace WakeMuse.Services;

/// <summary>
/// kind="verb" の受け口と、音声命令の状態を中継へ書く分。
///
/// 新しいコレクションは作らない。muse_commands に kind を1つ足し、既存の
/// BridgeEngine のレーンに載せる。非常用経路には入れない。非常用は読むことと
/// 止めることだけ、という性格を崩さないためだ。
///
/// 承認の判定は Ingest 側（TryAutoExecute）にある。ここが持つのは仕事の
/// 中身と、結果の書き方だけになる。失敗してもレコードは done のままで、
/// 読めない payload と知らない動詞だけを failed にする。命令としては
/// 処理が終わっているものまで failed にすると、送る側が「届かなかった」と
/// 「届いて転んだ」を区別できなくなる。
/// </summary>
public sealed partial class BridgeService
{
    DateTimeOffset _contextRetryAfter;   // 400 を食らったら5分だけ休んで、スキーマ追加後に自分で戻る
    string? _contextScopeSignature;       // 中継の文脈を書き直すべきかの判定用

    /// <summary>ブリッジの開始時に、動詞の部品へ旗と中継への書き方を渡す。</summary>
    void AttachVoiceRuntime()
    {
        VoiceRuntime.Services.Warmer.Allowed = WarmTargetAllowed;
        VoiceRuntime.AttachBridge(
            () => new SnapshotFlags(false, AdminMode, SessionActive, S.PcOn, (int)S.Level),
            // 発話の瞬間に画面側から呼ばれることがある。通信の続きを
            // UI スレッドへ戻さないよう、入口で裏へ移す
            snapshot => Task.Run(() => WriteVoiceContextAsync(snapshot)),
            // 範囲がオフなら空。動詞の結果も状態も、今までと1つも変わらない
            () => CurrentAccessPolicy().DisabledVerbCategories);
    }

    async Task<WorkOutcome> VerbWorkAsync(MuseCommand cmd, BridgeCommandOptions options, WorkContext ctx)
    {
        var result = await VoiceRuntime.Services.Dispatcher
            .ExecuteAsync(cmd.Payload, ctx.Token).ConfigureAwait(false);
        // 動詞の結果から通話を閉じる判定はしない。閉じるかどうかは
        // 通話の中の Muse が決めて call.end を叩く（2026-12-22）

        // 結果 JSON は result の verb_result と stdout の両方へ同じものを書く。
        // result フィールドの無い旧スキーマでも do.py が stdout から読めるように。
        // 実行直前の状態も同梱する。解釈には間に合わないが、返事の材料になる
        var json = result.ToJson();
        if (result.Fatal) json["fatal"] = true;
        if (VoiceRuntime.Services.Snapshot.Last is { } snapshot)
            json["context"] = VoiceRuntime.Services.Snapshot.Json(snapshot);
        json["human"] = result.HumanLine();
        options.VerbResult = json;

        if (result.Fatal)
        {
            return new WorkOutcome
            {
                ExitCode = -1,
                Stdout = VerbJson.Serialize(new Dictionary<string, object?> { ["verb_result"] = json }),
                Stderr = $"{result.Error?.Code}: {result.Error?.Message}",
            };
        }

        return new WorkOutcome
        {
            // 動詞が転んでも命令としては処理が終わっている。終了コードで
            // 成否を二重に表すと、status と食い違ったときに読み手が迷う
            ExitCode = 0,
            Stdout = VerbJson.Serialize(new Dictionary<string, object?> { ["verb_result"] = json }),
            Stderr = result.Ok ? "" : $"{result.Error?.Code}: {result.Error?.Message}",
        };
    }

    /// <summary>
    /// 致命扱い（読めない payload / 知らない動詞）かどうか。エンジンの
    /// 状態は「仕事が終わった」までしか言わないので、レコードの status は
    /// ここで決める。
    /// </summary>
    static bool VerbWasFatal(BridgeCommandOptions options) =>
        options.VerbResult is { } result
        && result.TryGetValue("fatal", out var fatal) && fatal is true;

    /// <summary>
    /// 状態を muse_session へ並行して書く。Muse 側は PocketBase を直接
    /// 読むだけなので、PC への往復にはならない。ハートビートの fg_title と
    /// 同じで、フィールドが無い環境では 400 を検知して5分休む（スキーマを足した後に再起動なしで戻るため、永久には止めない）。
    /// フィールドの追加は docs/voice-verbs.md に書いてある。
    /// </summary>
    async Task WriteVoiceContextAsync(ContextSnapshot snapshot)
    {
        _contextScopeSignature = ScopeSignature();
        await PatchVoiceContextAsync(new Dictionary<string, object?>
        {
            ["context_json"] = VerbJson.Serialize(VoiceRuntime.Services.Snapshot.Json(snapshot)),
            ["context_at"] = FormatPbDate(snapshot.At.UtcDateTime),
            ["context_line"] = VoiceRuntime.Services.Snapshot.Line(snapshot),
        });
    }

    /// <summary>
    /// ログの文字を今の設定で伏せる。非常用のログ確認だけでなく、緊急停止と
    /// 再起動の結果に付くログ末尾、本道の結果のログ末尾もここを通す。
    /// </summary>
    internal string? ScopedLog(string? text) => text is null
        ? null
        : ScopedValues.RedactText(text, CurrentAccessPolicy().DisabledVerbCategories);

    /// <summary>伏せてから末尾を取る。先に切ると JSON の値の終わりが読めない。</summary>
    internal string? ScopedLogTail(string id, int maxChars = 4000)
    {
        var text = ScopedLog(_engine.GetLogTail(id, int.MaxValue));
        return text is not null && text.Length > maxChars ? text[^maxChars..] : text;
    }

    internal IReadOnlyDictionary<string, string> ScopedLogs(
        IReadOnlyDictionary<string, string> logs) =>
        logs.ToDictionary(p => p.Key, p => ScopedLog(p.Value) ?? "");

    string ScopeSignature()
    {
        var policy = CurrentAccessPolicy();
        return policy.Enabled
            ? "on:" + string.Join(",", policy.DisabledVerbCategories.Order(StringComparer.Ordinal))
            : "off";
    }

    /// <summary>
    /// 範囲が変わったら、中継に残っている文脈を今の設定で書き直す。
    /// 次の合言葉まで放っておくと、絞る前に書いた音量や前面の題名が
    /// do.py context から読めたままになる。手元にスナップショットが
    /// 無ければ消す。古い状態を残すより、無い方が正直だ。
    /// ハートビートの拍で見るので、設定を変えてから30秒以内に揃う。
    /// </summary>
    async Task RefreshVoiceContextIfScopeChangedAsync()
    {
        var signature = ScopeSignature();
        if (_contextScopeSignature == signature || DateTimeOffset.Now < _contextRetryAfter) return;
        var first = _contextScopeSignature is null;
        _contextScopeSignature = signature;
        // 起動直後で範囲がオフなら触らない。前回の文脈は古いが、
        // 制限なしの人の使い方は今までと変えない
        if (first && signature == "off") return;
        if (VoiceRuntime.Services.Snapshot.Last is { } snapshot)
            await WriteVoiceContextAsync(snapshot);
        else
            await PatchVoiceContextAsync(new Dictionary<string, object?>
            {
                ["context_json"] = null,
                ["context_at"] = null,
                ["context_line"] = null,
            });
    }

    async Task PatchVoiceContextAsync(Dictionary<string, object?> payload)
    {
        if (DateTimeOffset.Now < _contextRetryAfter) return;
        try
        {
            if (!await EnsureSessionRecordAsync()) return;
            var res = await RequestAsync(HttpMethod.Patch,
                $"/api/collections/{SessionCollection}/records/{_sessionRecordId}", payload);
            if (res is null && _lastFailure == "400")
                _contextRetryAfter = DateTimeOffset.Now + TimeSpan.FromMinutes(5);
        }
        catch
        {
            // 状態が書けなくても発話そのものは止めない
        }
    }
}
