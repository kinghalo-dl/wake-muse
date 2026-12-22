using System.Text.Json;
using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 録り終わった発話を、文字にせず公式通話へそのまま聞かせる経路
/// （2026-12-19 本人決定。「ミューズ、〇〇して」は通話でなければ
/// ベッドから話しかける使い方が成立しない）。
///
/// 通話がマイクを取りに来た瞬間に、AudioContext の出口へ録音と
/// 実マイクの両方を繋いだ1本のストリームを渡す。ストリーム自体は
/// 最後まで差し替えないので、公式側から見れば普通のマイクが1本
/// あるだけだ。録音を流す間だけ実マイク側のゲインを落とし、終わったら
/// 少しのフェードで戻す。デバイスの選び直しも再交渉も起きない。
///
/// 接続前に流すと頭が落ちる。WebRTC は繋がる前の音を溜めてくれない
/// ためで、電話ボタンを押した直後から流す作りにはできない。だから
/// 電話ボタンを押す前に RTCPeerConnection と WebSocket を見張る形に
/// しておき、「相手の音声トラックが届いた（＝相手が入室している）」
/// を本命の合図にする。合図が取れない作りだった場合に備えて、
/// 接続完了から1.2秒、通話カードが出てから2.5秒、の順に控えを置く。
/// どれで流し始めたかは毎回ログへ残るので、向こうの作りが変わっても
/// 実物を見て直せる。
///
/// 挨拶との被りは、こちらでは避けようがない分がある。相手が入室した
/// 瞬間に発話を流し始めるので、通常は挨拶より先か同時になり、向こうの
/// 割り込み判定に掛かる。相手の音の水準も見張って、挨拶がいつ鳴り
/// 始めたかをログへ残す。
///
/// 実マイクは公式が渡してきた制約（エコーキャンセル等）を壊さず、
/// deviceId だけを足して取る。制約の他の項目を書き換えると、スピーカー
/// から回り込んだ Muse の声がそのまま戻って割り込みと読まれかねない。
/// 離れた声への手当ては、エコーを消した後の音へゲインとコンプレッサーを
/// 掛ける形にした。
///
/// どのデバイスを掴むかは合言葉側と統一する（2026-12-19 本人決定）。
/// 制約のまま任せると Chromium は Windows 既定を掴み、実機ではそれが
/// ほぼ無音の NGENUITY 仮想マイクだった。発話の再生は通っても、その後に
/// 本人が喋り続けた分が届かない。だから C# 側が
/// <see cref="WakeWordListener.ResolveCallMic"/> で対象（直近の実デバイス
/// → 設定ID → 候補順の自動）を決めて名前とIDを渡し、JS 側が Chromium の
/// enumerateDevices のラベルと突き合わせて exact で取り直す。対象が
/// 見つからない・exact が弾かれた回は既定マイクのストリームをそのまま
/// 使う。マイクの都合で通話自体を止めることはしない。
/// </summary>
internal sealed class CallVoice(FeatureContext f)
{
    /// <summary>次に始まる通話へ聞かせる発話。遷移の後、電話ボタンの直前に武装する。</summary>
    internal sealed record PendingCallVoice(byte[]? Wav, double MicGain, double ReplyGain, int ProbeOnly = 0, bool SkipJs = false);

    internal sealed record CallVoiceOutcome(bool Played, string Reason, string Events);

    PendingCallVoice? _pendingCallVoice;
    Task<CallVoiceOutcome>? _callVoiceTask;

    public void Queue(PendingCallVoice voice)
    {
        _pendingCallVoice = voice;
        _callVoiceTask = null;
    }

    public void Clear()
    {
        _pendingCallVoice = null;
        _callVoiceTask = null;
    }

    /// <summary>
    /// 電話ボタンを押す直前に呼ばれる（CallSession.StartAsync の中）。
    /// 遷移はページの読み直しなので、遷移前に仕込んだ JS は消える。
    /// 発話つきで武装に転んだら false で、呼び側は通話を始めずに文字経路へ落とす。
    /// 発話の無い回は手当てが掛からないだけで、通話は普通に始める。
    /// </summary>
    public async Task<bool> ArmPendingAsync()
    {
        var pending = _pendingCallVoice;
        _pendingCallVoice = null;
        // 発話の無い通話（合言葉だけ、受話器タップ）にも、離れた声への
        // 手当てと返事の音量だけは同じ形で掛ける。ベッドから「ミューズ」
        // だけ言って始めた通話が、続きのある回より聞き取りにくいのは変だ
        if (pending is { SkipJs: true }) { FeatureContext.LogCall("call voice skipped (diagnostic)"); return true; }
        pending ??= new PendingCallVoice(null,
            Math.Clamp(f.S.CallMicGainPercent, 50, 600) / 100.0,
            Math.Clamp(f.S.CallReplyVolumePercent, 50, 400) / 100.0);
        var core = f.CallPage.Core;
        if (core is null) return false;
        // 合言葉側と同じマイクを対象にする。この時点でリスナーは止まって
        // いる（通話の開始で WakeControl が止める）が、直近に実際に掴んでいた
        // 写しが残っている。リスナーが一度も動いていない回は設定IDと
        // 候補順のその場解決に落ちる。列挙は UI スレッドの外で。
        // 対象が決まらなくても通話は止めず、JS 側が既定マイクのまま進める
        var mic = await f.Mic.ResolveAsync();
        // ID はログへ出さない（判定に要るのは名前と経路だけ）
        FeatureContext.LogCall("call mic target", mic is null
            ? $"none configured={(string.IsNullOrWhiteSpace(f.S.MicDeviceId) ? "auto" : "set")}"
            : $"origin={mic.Origin} name={mic.FriendlyName}");
        try
        {
            var script = "window.__museCallVoiceArm = null;\n"
                + "(async () => { const B64 = "
                + JsonSerializer.Serialize(pending.Wav is null ? "" : Convert.ToBase64String(pending.Wav))
                + "; const MIC_GAIN = " + pending.MicGain.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                + "; const REPLY_GAIN = " + pending.ReplyGain.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                + "; const MIC = " + JsonSerializer.Serialize(new
                {
                    name = mic?.FriendlyName ?? "",
                    id = mic?.Id ?? "",
                    origin = mic?.Origin ?? "none",
                })
                + "; const PROBE = " + pending.ProbeOnly + ";\n" + CallVoiceJs + "\n})().then(r => { window.__museCallVoiceArm = r; })"
                + ".catch(e => { window.__museCallVoiceArm = 'js-rejected:' + String(e && e.message || e); });\n"
                + "'started'";
            await core.ExecuteScriptAsync(script).ConfigureAwait(true);
            var deadline = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < deadline)
            {
                await Task.Delay(50).ConfigureAwait(true);
                var raw = await core.ExecuteScriptAsync(
                    "window.__museCallVoiceArm === null ? '' : window.__museCallVoiceArm")
                    .ConfigureAwait(true);
                var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
                if (inner.Length == 0) continue;
                FeatureContext.LogCall("call voice arm", inner);
                if (!inner.StartsWith("armed", StringComparison.Ordinal)) return pending.Wav is null;
                if (pending.Wav is not null) _callVoiceTask = WatchCallVoiceAsync();
                else _ = LogCallVoiceMicAsync();
                return true;
            }
            FeatureContext.LogCall("call voice arm", "timeout");
            return pending.Wav is null;
        }
        catch (Exception ex)
        {
            FeatureContext.LogCall("call voice arm", "script-error " + ex.Message);
            return pending.Wav is null;
        }
    }

    /// <summary>
    /// 流し込みの結末を待つ。再生まで行けば Played、通話が立たずに
    /// 終われば失敗の理由が返る。通話そのものはこの後も続くので、
    /// ここで待つのは発話が渡ったかどうかだけだ。
    /// </summary>
    public async Task<CallVoiceOutcome> OutcomeAsync()
    {
        if (_callVoiceTask is null) return new CallVoiceOutcome(false, "not-armed", "");
        return await _callVoiceTask.ConfigureAwait(true);
    }

    async Task<CallVoiceOutcome> WatchCallVoiceAsync()
    {
        // 接続の合図（最大でカード+2.5秒）+ 発話の長さ。長い発話でも
        // 収まるよう上限は緩く置き、通話が立たなかった回は監視側の
        // 状態（開始中でも通話中でもない）で早めに畳む
        var deadline = Environment.TickCount64 + 180000;
        var gumDeadline = Environment.TickCount64 + 15000;
        var last = "";
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(200).ConfigureAwait(true);
            var core = f.CallPage.Core;
            if (core is null) break;
            string inner;
            try
            {
                var raw = await core.ExecuteScriptAsync(CallVoiceStateJs).ConfigureAwait(true);
                inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            }
            catch { continue; }
            if (inner.Length == 0)
            {
                // 通話が終わると元のチャットへ読み直しで戻るので、仕込んだ
                // JS は消える。消えたこと自体が「発話は渡らなかった」証拠で、
                // 直前に読めた出来事を残して畳む
                if (!f.Call.Active && Environment.TickCount64 > gumDeadline - 12000)
                {
                    FeatureContext.LogCall("call voice failed-page-gone", last);
                    return new CallVoiceOutcome(false, "failed-page-gone", last);
                }
                continue;
            }
            if (inner != last) FeatureContext.LogCall("call voice state", inner);
            last = inner;
            using var doc = JsonDocument.Parse(inner);
            var r = doc.RootElement;
            var phase = r.GetProperty("phase").GetString() ?? "";
            var events = r.GetProperty("events").GetString() ?? "";
            if (phase == "done")
            {
                FeatureContext.LogCall("call voice played", events);
                // 挨拶と返事の水準は再生の後にも出る。診断として少しだけ
                // 見張りを続けて、最後の出来事をログへ足す（結末はもう決まっている）
                _ = LogCallVoiceTailAsync();
                return new CallVoiceOutcome(true, r.GetProperty("trigger").GetString() ?? "", events);
            }
            if (phase.StartsWith("failed", StringComparison.Ordinal))
            {
                FeatureContext.LogCall("call voice " + phase, events);
                return new CallVoiceOutcome(false, phase, events);
            }
            if (phase == "armed" && Environment.TickCount64 > gumDeadline)
            {
                // 電話ボタンは押したのにマイクを取りに来ない。武装を解いて
                // から失敗にする（武装したまま残すと、次の録音へ渡りかねない）
                try { await core.ExecuteScriptAsync(
                    "(() => { const s = window.__museCallVoice; if (s) s.armed = false; return 'disarmed'; })()")
                    .ConfigureAwait(true); } catch { /* */ }
                FeatureContext.LogCall("call voice failed-no-getUserMedia", events);
                return new CallVoiceOutcome(false, "failed-no-getUserMedia", events);
            }
            if (phase is "armed" or "waiting" && !f.Call.Active
                && Environment.TickCount64 > gumDeadline - 5000)
            {
                FeatureContext.LogCall("call voice failed-call-never-started", events);
                return new CallVoiceOutcome(false, "failed-call-never-started", events);
            }
        }
        FeatureContext.LogCall("call voice watch timeout", last);
        return new CallVoiceOutcome(false, "watch-timeout", last);
    }

    /// <summary>
    /// 発話の無い通話（合言葉だけ、受話器タップ、トレイ）でも、マイクを
    /// どの経路で掴んだかをログへ残す。発話つきの回は WatchCallVoiceAsync
    /// が状態の変化を書くが、発話が無い回は誰もページの出来事を読まない
    /// ので、JS 側の mic-select はそのままではファイルへ届かない。
    /// </summary>
    async Task LogCallVoiceMicAsync()
    {
        var deadline = Environment.TickCount64 + 30000;
        var last = "";
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(300).ConfigureAwait(true);
            var core = f.CallPage.Core;
            if (core is null) return;
            try
            {
                var raw = await core.ExecuteScriptAsync(CallVoiceStateJs).ConfigureAwait(true);
                var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
                if (inner.Length == 0) continue;
                using var doc = JsonDocument.Parse(inner);
                var events = doc.RootElement.GetProperty("events").GetString() ?? "";
                last = events;
                if (events.Contains("mic-select@", StringComparison.Ordinal))
                {
                    FeatureContext.LogCall("call voice mic", events);
                    return;
                }
            }
            catch { /* 読み直しの最中。次で拾う */ }
        }
        FeatureContext.LogCall("call voice mic", "mic-select not seen in 30s " + last);
    }

    async Task LogCallVoiceTailAsync()
    {
        try
        {
            await Task.Delay(12000).ConfigureAwait(true);
            var core = f.CallPage.Core;
            if (core is null) return;
            var raw = await core.ExecuteScriptAsync(CallVoiceStateJs).ConfigureAwait(true);
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            if (inner.Length == 0) return;
            using var doc = JsonDocument.Parse(inner);
            FeatureContext.LogCall("call voice tail",
                doc.RootElement.GetProperty("events").GetString() ?? "");
        }
        catch { /* 診断が取れなくても通話は続いている */ }
    }

    const string CallVoiceStateJs = """
        (() => { const s = window.__museCallVoice;
          return s ? JSON.stringify({ phase: s.phase, trigger: s.trigger || '',
            events: s.events.join(' ') }) : ''; })()
        """;

    const string CallVoiceJs = MicTarget.AcquireJs + """
        if (PROBE === 2 || PROBE === 3) {
          // 切り分け用。2=マイクの差し替えだけ（選択は本道と同じ）、
          // 3=接続の見張りだけ（getUserMedia には触らないので選択もしない）
          const S2 = { armed: true, phase: 'armed', trigger: '', events: [], t0: performance.now() };
          window.__museCallVoice = S2;
          S2.ev = (n, d) => S2.events.push(n + '@' + Math.round(performance.now() - S2.t0) + (d ? '(' + d + ')' : ''));
          if (PROBE === 2) {
            const prev2 = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
            navigator.mediaDevices.getUserMedia = async c => {
              S2.ev('gum', JSON.stringify(c).slice(0, 120));
              // 音声の回は本道と同じマイク選択を通す。切り分けの対象は
              // 録音の合流と接続の見張りで、既定の仮想マイクを掴んだ回を
              // 「差し替えだけなら通る」と読むと判断を誤る
              const st = c && c.audio ? await acquireMic(prev2, c, S2.ev) : await prev2(c);
              S2.phase = 'waiting'; S2.ev('gum-done');
              return st;
            };
          } else {
            const OrigPC = window.RTCPeerConnection;
            const W = function (...a) { const pc = new OrigPC(...a); S2.ev('pc-created'); return pc; };
            W.prototype = OrigPC.prototype; window.RTCPeerConnection = W;
            const OrigWS = window.WebSocket;
            const WW = function (u, ...r) { const ws = new OrigWS(u, ...r); S2.ev('ws'); return ws; };
            WW.prototype = OrigWS.prototype;
            for (const k of ['CONNECTING','OPEN','CLOSING','CLOSED']) WW[k] = OrigWS[k];
            window.WebSocket = WW;
            S2.phase = 'waiting';
          }
          return 'armed probe=' + PROBE;
        }
        const S = { armed: false, phase: 'arming', trigger: '', events: [], t0: performance.now(),
                    connectedAt: 0, remoteAt: 0, cardAt: 0, gumAt: 0, replyRouted: 0,
                    // UI のオーブが読む水準（RMS）。アナライザは前から
                    // 挨拶と返事の記録に使っているもので、新しく音の経路へ
                    // 何かを割り込ませるわけではない
                    levels: { mic: 0, remote: 0 } };
        window.__museCallVoice = S;
        const ev = (name, detail) => {
          S.events.push(name + '@' + Math.round(performance.now() - S.t0)
            + (detail ? '(' + detail + ')' : ''));
          if (S.events.length > 60) S.events.splice(0, S.events.length - 60);
        };
        S.ev = ev;
        if (!window.__museCallErrProbe) {
          window.__museCallErrProbe = true;
          addEventListener('unhandledrejection', e => {
            const v = window.__museCallVoice;
            v && v.ev('unhandled', String(e.reason && (e.reason.message || e.reason) || '').slice(0, 160));
          });
          addEventListener('error', e => {
            const v = window.__museCallVoice;
            v && v.ev('js-error', String(e.message || '').slice(0, 160));
          });
          const origErr = console.error.bind(console);
          console.error = (...a) => {
            const v = window.__museCallVoice;
            if (v && v.phase !== 'done')
              v.ev('console-error', a.map(x => {
                try { return typeof x === 'string' ? x
                  : JSON.stringify(x, Object.getOwnPropertyNames(x || {}).concat(['message','name','code','status','cause'])); }
                catch (e) { return String(x && x.message || x); }
              }).join(' ').slice(0, 500));
            origErr(...a);
          };
        }

        // ── 接続の合図 ────────────────────────────────────────────────────
        // 電話ボタンの前に仕込む。押した後では、もう作られた接続を掴めない
        // コンストラクタは差し替えない。公式の SDK（Zenon）は
        // RTCPeerConnection を包んだだけで
        // "Failed to create MediaOnlySdpInfo" で通話ごと諦めた
        // （2026-12-19 実機。マイクの差し替えだけなら通話は立つ）。
        // 実例は prototype のメソッドが呼ばれた時点で掴む
        if (!window.__museCallProbe) {
          window.__museCallProbe = true;
          const seen = new WeakSet();
          const watch = pc => {
            if (!pc || seen.has(pc)) return;
            seen.add(pc);
            const v0 = window.__museCallVoice; v0 && v0.ev('pc-seen');
            try {
              pc.addEventListener('connectionstatechange', () => {
                const v = window.__museCallVoice; if (!v) return;
                v.ev('pc-' + pc.connectionState);
                if (pc.connectionState === 'connected' && !v.connectedAt)
                  v.connectedAt = performance.now();
              });
              pc.addEventListener('iceconnectionstatechange', () => {
                const v = window.__museCallVoice; if (!v) return;
                v.ev('ice-' + pc.iceConnectionState);
                if (/connected|completed/.test(pc.iceConnectionState) && !v.connectedAt)
                  v.connectedAt = performance.now();
              });
              pc.addEventListener('track', e => {
                const v = window.__museCallVoice; if (!v) return;
                v.ev('remote-' + e.track.kind);
                if (e.track.kind === 'audio') {
                  if (!v.remoteAt) v.remoteAt = performance.now();
                  v.watchRemote && v.watchRemote(e.track);
                }
              });
              pc.addEventListener('datachannel', () => {
                const v = window.__museCallVoice; v && v.ev('datachannel');
              });
              // 既に繋がっていた分も拾う
              const v = window.__museCallVoice;
              if (v && pc.connectionState === 'connected' && !v.connectedAt)
                v.connectedAt = performance.now();
            } catch (e) {}
          };
          const proto = window.RTCPeerConnection && RTCPeerConnection.prototype;
          if (proto) {
            for (const name of ['addTrack','addTransceiver','createOffer','createAnswer',
                                'setLocalDescription','setRemoteDescription']) {
              const orig = proto[name];
              if (typeof orig !== 'function') continue;
              proto[name] = function (...a) { watch(this); return orig.apply(this, a); };
            }
          }
          const wsSeen = new WeakSet();
          const wsProto = window.WebSocket && WebSocket.prototype;
          if (wsProto && wsProto.send) {
            const origSend = wsProto.send;
            wsProto.send = function (...a) {
              if (!wsSeen.has(this)) {
                wsSeen.add(this);
                const v = window.__museCallVoice;
                try { v && v.ev('ws', new URL(this.url).host + ',state=' + this.readyState); } catch (e) {}
              }
              return origSend.apply(this, a);
            };
          }
        }

        const ctx = new AudioContext();
        S.ctx = ctx;
        if (ctx.state !== 'running') { try { await ctx.resume(); } catch (e) {} }
        S.buffer = null;
        if (B64) {
          const bin = atob(B64);
          const bytes = new Uint8Array(bin.length);
          for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
          S.buffer = await ctx.decodeAudioData(bytes.buffer.slice(0));
        }

        // 相手の声の水準。挨拶がいつ鳴ったかと、返事が来たかどうかを見る
        S.watchRemote = track => {
          try {
            const src = ctx.createMediaStreamSource(new MediaStream([track]));
            const an = ctx.createAnalyser(); an.fftSize = 1024;
            src.connect(an);
            const buf = new Float32Array(an.fftSize);
            let loudSince = 0, peak = 0, firstLoud = 0, quietAt = 0;
            const timer = setInterval(() => {
              if (track.readyState === 'ended') { clearInterval(timer); S.levels.remote = 0; return; }
              an.getFloatTimeDomainData(buf);
              let sum = 0; for (const x of buf) sum += x * x;
              const rms = Math.sqrt(sum / buf.length);
              S.levels.remote = rms;
              peak = Math.max(peak, rms);
              const now = performance.now();
              if (rms > 0.01) {
                if (!loudSince) { loudSince = now;
                  if (!firstLoud) { firstLoud = now; ev('remote-voice-first'); }
                  else if (quietAt && now - quietAt > 700) ev('remote-voice-again');
                }
                quietAt = 0;
              } else if (loudSince && !quietAt) {
                quietAt = now;
                if (now - loudSince > 300)
                  ev('remote-voice-end', 'ms=' + Math.round(now - loudSince)
                    + ',peakRms=' + peak.toFixed(3));
                loudSince = 0;
              }
            }, 60);
          } catch (e) { ev('remote-watch-failed'); }
        };

        // 返事の音量。公式が相手の音を繋いだ要素を見つけて、要素自体は
        // 消音し、ゲインとリミッター越しに出し直す。システム音量とは別に
        // 効くので、配信の音量を下げていてもベッドから聞こえる大きさにできる
        S.routeReply = () => {
          if (REPLY_GAIN === 1) return;
          for (const el of document.querySelectorAll('audio, video')) {
            const st = el.srcObject;
            if (!st || !st.getAudioTracks || !st.getAudioTracks().length) continue;
            if (el.__museRouted) continue;
            el.__museRouted = true;
            try {
              const src = ctx.createMediaStreamSource(st);
              const comp = ctx.createDynamicsCompressor();
              comp.threshold.value = -18; comp.ratio.value = 12;
              comp.attack.value = 0.003; comp.release.value = 0.2;
              const g = ctx.createGain(); g.gain.value = REPLY_GAIN;
              src.connect(g); g.connect(comp); comp.connect(ctx.destination);
              el.muted = true;
              S.replyRouted++;
              ev('reply-routed', el.tagName.toLowerCase() + ',gain=' + REPLY_GAIN);
            } catch (e) { ev('reply-route-failed', String(e && e.message || e).slice(0, 60)); }
          }
        };

        const prev = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
        S.armed = true;
        S.phase = 'armed';
        navigator.mediaDevices.getUserMedia = async (constraints) => {
          const wantsAudio = !!(constraints && constraints.audio);
          if (!S.armed || !wantsAudio) return await prev(constraints);
          if (PROBE) { S.armed = false; S.phase = 'waiting'; S.gumAt = performance.now();
            ev('probe-getUserMedia', JSON.stringify(constraints).slice(0, 180));
            const st = await acquireMic(prev, constraints, ev);
            const tr = st.getAudioTracks()[0];
            ev('probe-track', (tr && tr.label || '') + ',' + JSON.stringify(tr.getSettings()));
            setInterval(() => { S.routeReply();
              if (!S.cardAt && document.querySelector('[data-muse-call-card], [class*="voice-video"]')) { S.cardAt = performance.now(); ev('card'); } }, 100);
            return st; }
          S.armed = false;                 // 1回だけ。以後は実マイクへ素通し
          S.phase = 'waiting';
          S.gumAt = performance.now();
          ev('getUserMedia', JSON.stringify(constraints).slice(0, 180));
          if (ctx.state !== 'running') { try { await ctx.resume(); } catch (e) {} }

          // 実マイクは合言葉側と同じデバイスを、公式の制約へ deviceId だけ
          // 足して取る（見つからない・弾かれた回は既定のまま）。
          // 既定すら取れなくても録音だけは聞かせる
          let real = null;
          try { real = await acquireMic(prev, constraints, ev); }
          catch (e) { ev('real-mic-failed', String(e && e.name || e)); }

          const dest = ctx.createMediaStreamDestination();
          const micGain = ctx.createGain();
          micGain.gain.value = S.buffer ? 0 : MIC_GAIN;  // 録音の間だけ部屋の音を入れない
          if (real) {
            const track = real.getAudioTracks()[0];
            ev('real-mic', (track && track.label || '').slice(0, 50) + ','
              + JSON.stringify(track && track.getSettings ? track.getSettings() : {}).slice(0, 200));
            const src = ctx.createMediaStreamSource(real);
            // 離れた声は小さい。エコーを消した後の音へ、圧縮してから
            // ゲインを掛ける。素のゲインだけだと、近づいたときに割れる
            const comp = ctx.createDynamicsCompressor();
            comp.threshold.value = -42; comp.knee.value = 24; comp.ratio.value = 4;
            comp.attack.value = 0.005; comp.release.value = 0.25;
            src.connect(comp); comp.connect(micGain);
            // 実マイクが生きている証拠。復帰後の水準を1回だけ残す
            const an = ctx.createAnalyser(); an.fftSize = 1024;
            comp.connect(an); S.micAnalyser = an;
          }
          micGain.connect(dest);
          // 自分の水準。録音を流している間は、その録音こそが「自分の声」
          // なので、実マイクと再生の大きい方を出す。読み取りだけの
          // アナライザで、音の経路には何も足さない
          const levelBuf = new Float32Array(1024);
          const rmsOf = an => {
            if (!an) return 0;
            an.getFloatTimeDomainData(levelBuf);
            let sum = 0; for (const x of levelBuf) sum += x * x;
            return Math.sqrt(sum / levelBuf.length);
          };
          S.micLevelTimer = setInterval(() => {
            S.levels.mic = Math.max(rmsOf(S.micAnalyser),
              S.phase === 'playing' ? rmsOf(S.playAnalyser) : 0);
          }, 60);
          S.destTrack = dest.stream.getAudioTracks()[0];
          // AudioContext の出口のトラックは、デバイス由来の制約
          // （エコーキャンセルや deviceId）を後から当てられると弾くことが
          // ある。公式が applyConstraints で転んで通話ごと諦める形を
          // 避けるため、制約は受け流し、設定の読み取りは実マイクの
          // ものを返す。音そのものは実マイクと録音の合流で変わらない
          try {
            const realTrack = real && real.getAudioTracks()[0];
            S.destTrack.applyConstraints = async c => { ev('applyConstraints', JSON.stringify(c || {}).slice(0, 140)); };
            if (realTrack && realTrack.getSettings) {
              const settings = realTrack.getSettings();
              S.destTrack.getSettings = () => settings;
              S.destTrack.getCapabilities = () => (realTrack.getCapabilities ? realTrack.getCapabilities() : {});
              S.destTrack.getConstraints = () => (realTrack.getConstraints ? realTrack.getConstraints() : {});
              try { Object.defineProperty(S.destTrack, 'label', { value: realTrack.label }); } catch (e) {}
            }
          } catch (e) { ev('track-masquerade-failed', String(e && e.message || e).slice(0, 80)); }
          ev('ctx', ctx.state + ',' + ctx.sampleRate);

          // 公式が渡したトラックを止めたら、裏の実マイクも止める。
          // stop() は ended を発火しないので、状態を見に行くしかない
          const cleanup = setInterval(() => {
            S.routeReply();
            if (S.destTrack && S.destTrack.readyState === 'ended') {
              clearInterval(cleanup);
              clearInterval(S.micLevelTimer);
              S.levels.mic = 0; S.levels.remote = 0;
              if (real) for (const t of real.getTracks()) t.stop();
              ev('cleaned-up');
              try { ctx.close(); } catch (e) {}
            }
          }, 400);

          const play = trigger => {
            S.trigger = trigger;
            S.phase = 'playing';
            ev('play', trigger + ',audioMs=' + Math.round(S.buffer.duration * 1000));
            const src = ctx.createBufferSource();
            src.buffer = S.buffer;
            src.connect(dest);
            const an = ctx.createAnalyser(); an.fftSize = 1024;
            src.connect(an); S.playAnalyser = an;   // 表示用の読み取りだけ
            // 頭に少し無音を置く。向こうの声判定が立ち上がる前に
            // 1音目が過ぎると、その分だけ頭が欠けて聞こえる
            const startAt = ctx.currentTime + 0.25;
            src.start(startAt);
            const endAt = startAt + S.buffer.duration;
            // 言い終わりの無音を向こうに見せてから実マイクへ戻す。
            // すぐ戻すと、部屋のノイズが発話の続きと読まれて
            // 返事の開始が遅れる
            micGain.gain.setValueAtTime(0, endAt + 0.6);
            micGain.gain.linearRampToValueAtTime(MIC_GAIN, endAt + 0.85);
            setTimeout(() => {
              S.phase = 'done';
              ev('mic-restored', 'gain=' + MIC_GAIN);
              // 復帰した実マイクの水準。0のままなら繋ぎ直しが転んでいる
              if (S.micAnalyser) {
                let peak = 0, n = 0;
                const buf = new Float32Array(S.micAnalyser.fftSize);
                const t = setInterval(() => {
                  S.micAnalyser.getFloatTimeDomainData(buf);
                  for (const x of buf) peak = Math.max(peak, Math.abs(x));
                  if (++n >= 40) { clearInterval(t); ev('mic-peak-4s', peak.toFixed(4)); }
                }, 100);
              }
            }, (endAt - ctx.currentTime + 0.85) * 1000);
          };

          if (!S.buffer) { S.phase = 'live'; ev('mic-live', 'gain=' + MIC_GAIN); return dest.stream; }
          const waiter = setInterval(() => {
            const now = performance.now();
            S.routeReply();
            if (!S.cardAt && document.querySelector(
                  '[data-muse-call-card], [class*="voice-video"]')) {
              S.cardAt = now;
              const btns = [...document.querySelectorAll('button')]
                .map(b => b.getAttribute('aria-label') || '')
                .filter(x => /通話|ミュート|call|mute/i.test(x)).slice(0, 5);
              ev('card', btns.join('/'));
            }
            let trigger = '';
            // 本命は相手の入室。接続完了だけでは、相手がまだ居ない
            // ことがある（その間に流した音は誰も聞いていない）
            if (S.remoteAt && now >= S.remoteAt + 100) trigger = 'remote-track';
            else if (S.connectedAt && now >= S.connectedAt + 1200) trigger = 'connected+1200';
            else if (S.cardAt && now >= S.cardAt + 2500) trigger = 'card+2500';
            if (trigger) { clearInterval(waiter); play(trigger); return; }
            if (now - S.gumAt > 20000) {
              clearInterval(waiter);
              // 合図が1つも取れないまま20秒。カードすら無ければ通話が
              // 立っていないので失敗にし、実マイクは戻しておく
              S.phase = 'failed-no-connection-signal';
              micGain.gain.value = MIC_GAIN;
              ev('gave-up');
            }
          }, 50);

          return dest.stream;
        };
        return 'armed audioMs=' + (S.buffer ? Math.round(S.buffer.duration * 1000) : 0)
          + ' ctxRate=' + ctx.sampleRate + ' micGain=' + MIC_GAIN + ' replyGain=' + REPLY_GAIN;
        """;
}
