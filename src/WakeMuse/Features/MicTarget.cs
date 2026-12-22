using WakeMuse.Services;

namespace WakeMuse.Features;

/// <summary>
/// 通話と音声入力で掴むマイクの決め方。合言葉側が実際に掴んでいた
/// デバイスへ揃える。どちらかだけが既定の仮想マイクを掴む形にしない。
/// </summary>
internal sealed class MicTarget(FeatureContext f)
{
    /// <summary>合言葉側と同じマイクの対象。通話と音声入力で共有する。</summary>
    public async Task<WakeWordListener.CallMicTarget?> ResolveAsync()
    {
        try
        {
            var wake = f.Listener;
            var configuredId = f.S.MicDeviceId;
            return await Task.Run(() => wake.ResolveCallMic(configuredId))
                .ConfigureAwait(true);
        }
        catch (Exception ex) { FeatureContext.LogCall("mic resolve error", ex.Message); return null; }
    }

    // マイク選択だけを分けて持つ。通話と音声入力の両方が同じ選び方を
    // 使うので、片方だけ既定の仮想マイクを掴む形にはならない。
    // 読むのは MIC（{name,id,origin}）だけで、acquireMic を定義する。
    internal const string AcquireJs = """
        const sleep = ms => new Promise(r => setTimeout(r, ms));

        // ── マイク選択 ────────────────────────────────────────────────────
        // C# 側が決めた対象（MIC.name は WASAPI の FriendlyName、MIC.id は
        // MMDevice.ID）を、Chromium の列挙ラベルと突き合わせて exact で
        // 取る。ID は Chromium 側では普通ハッシュ化されていて一致しない
        // ので、実質は名前の突き合わせになる。FriendlyName とラベルは
        // 近いが同一の保証は無い（Chromium は USB 機器の末尾へ (vid:pid)
        // を足すし、「マイク」と Microphone のような食い違いもありうる）。
        // だから完全一致で止めず、正規化した一致 → 空白を潰した一致 →
        // 包含 → 特徴的な語の一致、の順に点数で選ぶ。
        //
        // どの経路でも、掴めなかったら既定マイクのストリームをそのまま
        // 返す。マイクの都合で通話自体を止めることはしない。既定そのものが
        // 取れない回だけは今まで通り例外のままにして、呼び側の扱い
        // （本道は録音だけ聞かせる、診断は公式へそのまま返す）を変えない。
        const micNorm = s => String(s || '').normalize('NFKC').toLowerCase()
          .replace(/\([0-9a-f]{4}:[0-9a-f]{4}\)\s*$/, ' ')
          .replace(/^\s*(default|communications?|既定|デフォルト|通信)\s*[-:]\s*/, '')
          .replace(/[()\[\]{}<>・,;:\/\\|_+\-.'"`~!?@#$%^&*=]+/g, ' ')
          .replace(/\s+/g, ' ').trim();
        // どのマイクにも付く語。これだけで一致と読むと、対象が居ない回に
        // 別のマイクを掴む（HyperX の仮想と SoloCast のような組み合わせ）
        const micGeneric = new Set(['microphone', 'mic', 'マイク', 'マイクロフォン',
          'audio', 'オーディオ', 'device', 'デバイス', 'input', '入力',
          'recording', '録音', 'sound', 'サウンド', 'default', '既定',
          'デフォルト', 'communications', 'communication', '通信']);
        const micDistinctive = s => micNorm(s).split(' ').filter(t => t
          && !micGeneric.has(t)
          && (t.length > 1 || /[0-9]/.test(t) || /[^\x00-\x7f]/.test(t)));
        const micMatch = devices => {
          if (!MIC.name && !MIC.id) return null;
          const target = micNorm(MIC.name);
          const targetCompact = target.replace(/ /g, '');
          const targetTokens = micDistinctive(MIC.name);
          let best = null;
          for (const d of devices) {
            // default / communications は疑似デバイス。ラベルには既定の
            // デバイス名が入っているので、掴むと既定任せに逆戻りする
            if (!d || !d.deviceId || d.deviceId === 'default'
              || d.deviceId === 'communications') continue;
            let score = 0, method = '';
            if (MIC.id && String(d.deviceId).toLowerCase() === String(MIC.id).toLowerCase()) {
              score = 1000; method = 'id';
            } else if (d.label && target) {
              const n = micNorm(d.label);
              const c = n.replace(/ /g, '');
              if (!n) continue;
              if (String(d.label).trim() === String(MIC.name).trim()) {
                score = 900; method = 'exact';
              } else if (n === target) {
                score = 850; method = 'normalized';
              } else if (c === targetCompact) {
                score = 830; method = 'compact';
              } else {
                const labelTokens = micDistinctive(d.label);
                // 特徴的な語が両方にある回だけ緩い一致を見る
                if (targetTokens.length && labelTokens.length) {
                  const contains = (a, b) => {
                    const short = a.length <= b.length ? a : b;
                    const long = a.length <= b.length ? b : a;
                    if (short.length < 4 || !long.includes(short)) return 0;
                    const ratio = short.length / long.length;
                    // 「hyperx」だけの包含で別の HyperX 機器を掴まない程度の線
                    return ratio >= 0.4 ? 600 + ratio * 100 : 0;
                  };
                  const containsScore = Math.max(contains(target, n),
                    contains(targetCompact, c));
                  const used = new Set();
                  let matched = 0;
                  for (const t of targetTokens) {
                    let i = labelTokens.findIndex((x, j) => !used.has(j) && x === t);
                    if (i < 0) i = labelTokens.findIndex((x, j) => !used.has(j)
                      && Math.min(x.length, t.length) >= 4
                      && (x.includes(t) || t.includes(x)));
                    if (i >= 0) { used.add(i); matched++; }
                  }
                  const dice = matched
                    ? 2 * matched / (targetTokens.length + labelTokens.length) : 0;
                  // 1語だけの共有（hyperx 等）は dice 0.5 で止まる。そこは
                  // 一致にしない。2語以上合っていれば同じ機器と読める
                  const tokenScore = matched && (dice > 0.5 || (matched >= 2 && dice >= 0.5))
                    ? 400 + dice * 100 : 0;
                  if (containsScore || tokenScore) {
                    score = Math.max(containsScore, tokenScore);
                    method = containsScore >= tokenScore ? 'contains' : 'tokens';
                  }
                }
              }
            }
            if (!score) continue;
            score = Math.round(score);
            if (!best || score > best.score) best = { device: d, score, method, tied: 1 };
            else if (score === best.score) best.tied++;
          }
          return best;
        };
        const acquireMic = async (orig, constraints, log) => {
          const replaced = !!(constraints && constraints.audio
            && typeof constraints.audio === 'object' && constraints.audio.deviceId);
          const enumerate = async () => {
            try {
              return { devices: (await navigator.mediaDevices.enumerateDevices())
                .filter(d => d.kind === 'audioinput'), error: '' };
            } catch (e) { return { devices: [], error: String(e && e.name || e) }; }
          };
          // 公式の制約（エコーキャンセル等）は壊さず、deviceId だけ足す。
          // audio が true の回はオブジェクトへ広げる
          const exactConstraints = id => {
            const audio = constraints && constraints.audio;
            return { ...constraints,
              audio: (audio && typeof audio === 'object')
                ? { ...audio, deviceId: { exact: id } }
                : { deviceId: { exact: id } } };
          };
          const finish = (route, stream, devices, match, reason) => {
            const track = stream && stream.getAudioTracks && stream.getAudioTracks()[0];
            // 実機確認はこの2行で判定する。列挙ラベルは長すぎない範囲で切る
            log('mic-devices', JSON.stringify(devices.slice(0, 10)
              .map(d => String(d.label || '(empty)').slice(0, 60))
              .concat(devices.length > 10 ? ['+' + (devices.length - 10)] : [])));
            log('mic-select', JSON.stringify({ route, origin: MIC.origin || 'none',
              target: MIC.name || '',
              matched: match ? String(match.device.label || '') : '',
              method: match ? match.method : '',
              ...(match ? { score: match.score } : {}),
              ...(match && match.tied > 1 ? { tied: match.tied } : {}),
              grabbed: track ? String(track.label || '') : '',
              ...(reason ? { reason } : {}),
              ...(replaced ? { replacedDeviceId: true } : {}) }));
            return stream;
          };
          // 既定すら取れない回も、判定の材料を残してから例外のまま返す
          const takeDefault = async (devices, match, reason) => {
            try { return await orig(constraints); }
            catch (e) {
              finish('failed', null, devices, match,
                (reason ? reason + ';' : '') + 'default-failed:' + String(e && e.name || e));
              throw e;
            }
          };

          if (!MIC.name && !MIC.id) {
            const stream = await takeDefault([], null, 'no-target');
            const listed = await enumerate();
            return finish('fallback-default', stream, listed.devices, null, 'no-target');
          }
          let listed = await enumerate();
          let match = micMatch(listed.devices);
          if (match) {
            // ラベルが既に出ている回（WebView2 は許可済みのことが多い）は、
            // 既定を開かずにそのまま対象を取る
            try {
              return finish('exact', await orig(exactConstraints(match.device.deviceId)),
                listed.devices, match, '');
            } catch (e) {
              const reason = 'exact-failed:' + String(e && e.name || e);
              return finish('fallback-default',
                await takeDefault(listed.devices, match, reason), listed.devices, match, reason);
            }
          }
          // ラベルがまだ空か、一致が無い。まず既定で1回取るとラベルが出る
          // ので、列挙し直してから突き合わせる。既定のストリームは対象が
          // 掴めるまで開いたままにして、転んだらそのまま使う
          const fallback = await takeDefault(listed.devices, null, '');
          const relisted = await enumerate();
          if (relisted.devices.length || !listed.devices.length) listed = relisted;
          match = micMatch(listed.devices);
          if (!match) {
            return finish('fallback-default', fallback, listed.devices, null,
              listed.error ? 'enumerate-failed:' + listed.error
                : !listed.devices.length ? 'no-audioinput'
                : !listed.devices.some(d => d.label) ? 'no-labels' : 'no-match');
          }
          let currentId = '';
          try {
            const t = fallback.getAudioTracks()[0];
            currentId = t && t.getSettings ? String(t.getSettings().deviceId || '') : '';
          } catch (e) {}
          if (currentId && currentId === match.device.deviceId)
            return finish('already-selected', fallback, listed.devices, match, '');
          try {
            const exact = await orig(exactConstraints(match.device.deviceId));
            for (const t of fallback.getTracks()) t.stop();
            return finish('exact-after-default', exact, listed.devices, match, '');
          } catch (e) {
            return finish('fallback-default', fallback, listed.devices, match,
              'exact-failed:' + String(e && e.name || e));
          }
        };

        """;
}
