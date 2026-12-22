using System.Text.Json;

namespace WakeMuse.Features;

/// <summary>
/// 録り終わった発話を、muse.ai 自身の音声入力へ流し込む経路。
///
/// 文字化はこちらで持たない。公式のマイクボタンを押す直前にだけ
/// getUserMedia を差し替えて、録音を再生するストリームを渡し、終わったら
/// 停止を押して入力欄の文字を読む。認識の質と辞書は向こうのものが一番
/// 良く、こちらの Vosk（小モデル）で文字化すると固有名詞が崩れる。
///
/// 差し替えの範囲は命令の間だけに閉じてある。
///
///   ・差し替えるのは流し込む直前で、偽のストリームを1回渡した時点で
///     解除する。再生の間も武装したままだと、その間に通話が始まった回に
///     通話へ録音が渡りかねない
///   ・武装していない呼び出しは、元の getUserMedia へそのまま素通しする。
///     通話は常に実マイクで、ここを通っても何も変わらない
///   ・失敗した回も finally で解除する。武装したまま残る形は作らない
///
/// 経路は WebView2 の正規の JS 実行（ExecuteScriptAsync）で、CDP は
/// 使わない。実験（2026-12-19）は CDP で測ったが、常時デバッグの口を
/// 開けておく理由は無く、アプリの中からなら正規の口で同じことができる。
///
/// 実測で分かっていること。ピッチ保持の2倍・2.5倍は正しく読めて3倍で
/// 崩れた。再生速度を上げるだけだと2倍で既に崩れるので、速くするのは
/// 音の側（VoiceVerbs.TimeStretch）で済ませて、ここでは等速で流す。
/// 文字は停止を押した300ms前後あとに一度に出て、録音中に途中結果は
/// 出ない。16kHz でも48kHz でも精度は同じだった。
/// </summary>
internal sealed class VoiceInject(FeatureContext f)
{
    internal sealed record InjectResult(
        bool Ok, string Reason, string Text, string TextBefore, long AudioMs,
        long TranscribeMs, string Diag);

    /// <summary>
    /// wav を公式の音声入力へ流して、入力欄へ入った文字を返す。
    /// 入力欄に下書きがある回は何もせずに返す（書きかけを消す方が悪い）。
    /// 送信はここではしない。文字を確認してから送るのは呼び側の仕事。
    /// </summary>
    public async Task<InjectResult> InjectAsync(byte[] wav)
    {
        if (f.Chat.Core is not { } core)
            return new InjectResult(false, "webview-not-ready", "", "", 0, 0, "");
        try
        {
            // ボタンの探索はマイクボタンと同じ1本を使う。ここで別の採点を
            // 持つと、DOM が変わったときに直す場所が2つになる。
            //
            // ExecuteScriptAsync は Promise を待たない（2026-12-19 実測。
            // async な即時実行関数を渡すと空のオブジェクトが即座に返る）。
            // 実験は CDP の awaitPromise で待てていたが、正規の口では
            // 結果を window へ置かせて、こちらが取りに行く形になる
            var script = "window.__voiceAction = (ACTION) => {\n" + Composer.VoiceJs + "\n};\n"
                         + "window.__museVoiceResult = null;\n"
                         + "(async () => { const B64 = "
                         + JsonSerializer.Serialize(Convert.ToBase64String(wav)) + ";\n"
                         + InjectJs + "\n})().then(r => { window.__museVoiceResult = r; })"
                         + ".catch(e => { window.__museVoiceResult = JSON.stringify("
                         + "{ok:false,reason:'js-rejected',text:'',textBefore:'',audioMs:0,"
                         + "transcribeMs:0,diag:String(e && e.message || e)}); });\n"
                         + "'started'";
            await core.ExecuteScriptAsync(script).ConfigureAwait(true);

            // 音の長さぶんと文字化のぶんだけ待つ。上限を置くのは、向こうが
            // 固まった回にマイクの顔が文字起こし中のまま残らないため
            var deadline = Environment.TickCount64 + 120000;
            var inner = "";
            while (Environment.TickCount64 < deadline)
            {
                await Task.Delay(200).ConfigureAwait(true);
                var raw = await core.ExecuteScriptAsync(
                    "window.__museVoiceResult === null ? '' : window.__museVoiceResult")
                    .ConfigureAwait(true);
                inner = JsonSerializer.Deserialize<string>(raw) ?? "";
                if (inner.Length > 0) break;
            }
            if (inner.Length == 0)
            {
                await DisarmAsync();
                await f.Composer.ActAsync("cancel");
                return new InjectResult(false, "inject-timeout", "", "", 0, 0, "");
            }
            using var doc = JsonDocument.Parse(inner);
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
            long N(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number
                ? (long)v.GetDouble() : 0;
            return new InjectResult(
                r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
                S("reason"), S("text"), S("textBefore"), N("audioMs"), N("transcribeMs"), S("diag"));
        }
        catch (Exception ex)
        {
            // 武装したまま残らないように、解除だけは別に試す
            try { await core.ExecuteScriptAsync(DisarmJs).ConfigureAwait(true); } catch { /* */ }
            return new InjectResult(false, "script-error", "", "", 0, 0, ex.Message);
        }
    }

    /// <summary>差し替えを解除する（通話の開始前など、念のため呼んでよい）。</summary>
    public async Task DisarmAsync()
    {
        if (f.Chat.Core is not { } core) return;
        try { await core.ExecuteScriptAsync(DisarmJs).ConfigureAwait(true); } catch { /* */ }
    }

    const string DisarmJs =
        "(() => { if (window.__museVoice) window.__museVoice.armed = false; return 'disarmed'; })()";

    const string InjectJs = """
        const sleep = ms => new Promise(r => setTimeout(r, ms));
        const R = { ok: false, reason: '', text: '', textBefore: '', audioMs: 0, transcribeMs: 0, diag: '' };
        const action = a => JSON.parse(window.__voiceAction(a));

        // 差し替えは1回だけ入れて、元の関数を保持する。武装していない
        // 呼び出し（通話を含む）は、元へそのまま素通しする
        if (!window.__museVoice) {
          const v = { armed: false, buffer: null, ctx: null, playEnd: 0, calls: [],
                      orig: navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices) };
          window.__museVoice = v;
          navigator.mediaDevices.getUserMedia = async (constraints) => {
            const wantsAudio = !!(constraints && constraints.audio);
            if (!v.armed || !wantsAudio || !v.buffer) {
              v.calls.push('real');
              return await v.orig(constraints);
            }
            // 1回渡した時点で解除する。再生の間も武装したままだと、その間に
            // 通話が始まった回に通話へ録音が渡りかねない
            v.armed = false;
            v.calls.push('fake');
            const ctx = v.ctx || (v.ctx = new AudioContext());
            if (ctx.state !== 'running') { try { await ctx.resume(); } catch (e) {} }
            const dest = ctx.createMediaStreamDestination();
            const src = ctx.createBufferSource();
            src.buffer = v.buffer;
            src.connect(dest);
            const pad = 0.12;
            src.start(ctx.currentTime + pad);
            v.playEnd = performance.now() + pad * 1000 + v.buffer.duration * 1000;
            return dest.stream;
          };
        }
        const v = window.__museVoice;
        v.calls = [];

        try {
          const before = action('state');
          R.textBefore = before.text || '';
          R.diag = before.diag || '';
          if (!before.ok) { R.reason = before.reason || 'no-composer'; return JSON.stringify(R); }
          if (before.recording) { R.reason = 'already-recording'; return JSON.stringify(R); }
          // 書きかけがある回は触らない。声の命令で手で打った文字が消えるのは、
          // 命令が1回通らないよりずっと悪い
          if (R.textBefore.trim()) { R.reason = 'draft-present'; return JSON.stringify(R); }

          const bin = atob(B64);
          const bytes = new Uint8Array(bin.length);
          for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
          v.ctx = v.ctx || new AudioContext();
          if (v.ctx.state !== 'running') { try { await v.ctx.resume(); } catch (e) {} }
          v.buffer = await v.ctx.decodeAudioData(bytes.buffer.slice(0));
          R.audioMs = Math.round(v.buffer.duration * 1000);

          v.armed = true;
          v.playEnd = 0;
          const started = action('start');
          if (!started.ok) { v.armed = false; R.reason = 'mic-' + started.reason; R.diag = started.diag; return JSON.stringify(R); }

          // 向こうがマイクを取りに来るのを待つ。来ないまま待つと、録音UIだけ
          // 出た状態で固まるので、その回は取り消して戻す
          let waited = 0;
          while (!v.calls.includes('fake') && waited < 4000) { await sleep(50); waited += 50; }
          if (!v.calls.includes('fake')) {
            v.armed = false;
            action('cancel');
            R.reason = 'getUserMedia-not-called';
            R.diag = 'calls=' + v.calls.join(',') + ' ' + (action('state').diag || '');
            return JSON.stringify(R);
          }

          // 音が終わるまで待って、少し余裕を置いてから止める。語尾の子音を
          // 切り落とさないための200msで、実験でもこの値で読めていた
          while (performance.now() < v.playEnd + 200) await sleep(50);
          const tStop = performance.now();
          // 停止は1回で諦めない。ピルの作り直しやアニメーションの
          // 途中に当たると空振りする回があり、そのまま返すと公式側が
          // 録り続ける。粘っても止まらない回は取り消しまで試す。
          // 文字は捨てることになるが、録りっぱなしを残す方がずっと悪い
          let stopped = action('stop');
          while (!stopped.ok && performance.now() - tStop < 2500) {
            await sleep(50);
            stopped = action('stop');
          }
          if (!stopped.ok) {
            const ca = action('cancel');
            R.reason = 'stop-' + stopped.reason;
            R.diag = (stopped.summary || '') + ' cancel=' + ca.reason
              + ' pill=' + !!ca.pill + ' ' + (stopped.diag || '');
            return JSON.stringify(R);
          }

          // 文字は停止の300ms前後あとに一度に出る。長さで伸びるので、
          // 音の長さに応じた上限まで、安定するのを待つ
          let prev = '', stableSince = 0;
          const deadline = performance.now() + Math.max(12000, R.audioMs * 1.5);
          while (performance.now() < deadline) {
            await sleep(100);
            const s = action('state');
            const t = (s.text || '').trim();
            if (t && t === prev) {
              if (!stableSince) stableSince = performance.now();
              if (performance.now() - stableSince > 500) break;
            } else { stableSince = 0; prev = t; }
            if (!t && !s.busy && !s.recording && performance.now() - tStop > 8000) break;
          }
          R.transcribeMs = Math.round(performance.now() - tStop);
          R.text = (action('state').text || '').trim();
          R.ok = R.text.length > 0;
          R.reason = R.ok ? 'transcribed' : 'empty-transcript';
          return JSON.stringify(R);
        } catch (e) {
          R.reason = 'js-error';
          R.diag = String(e && e.message || e);
          return JSON.stringify(R);
        } finally {
          v.armed = false;
          v.buffer = null;
        }
        """;
}
