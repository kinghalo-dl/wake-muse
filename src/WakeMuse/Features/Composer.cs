using System.Text.Json;

namespace WakeMuse.Features;

/// <summary>
/// 入力欄の操作。muse.ai 自身のマイク・停止・送信を押し、文字を読み書きする。
///
/// 音声認識はこちらで持たない。muse.ai の入力欄にあるマイク・停止・送信の
/// ボタンを JS で見つけて click するだけにしてある。理由は2つで、認識の質と
/// 辞書は向こうのものが一番良く、こちらで録音して文字を流し込むと入力欄の
/// 内部状態（React の state）と食い違う場所が必ず出るためだ。
///
/// セレクタは1本に賭けない。muse.ai の DOM は予告なく変わるし、表示言語でも
/// ラベルが変わる。そこで「入力欄を先に特定して、その近傍のボタンだけを候補に
/// する」順序にして、候補を aria-label / title / data-testid（日英）、
/// aria-pressed、SVG の形、入力欄との距離と位置で採点する。見つからなかった
/// 回は候補の一覧ごとログへ残すので、次に直すときは実物を見て直せる。
/// </summary>
internal sealed class Composer(FeatureContext f)
{
    /// <param name="Summary">空振りと summary の回だけ入る画面の要約
    /// （候補の数・UIのラベル・ピルと入力欄の有無。チャット本文は
    /// 入らない）。state のポーリングでは常に空だ。</param>
    internal sealed record VoiceResult(
        bool Ok, string Reason, string Text, bool Recording, string Diag, bool Busy = false,
        bool Pill = false, bool HasComposer = false, string Summary = "");

    /// <summary>
    /// action: probe / start / stop / cancel / send / clear / state / summary。
    /// 戻り値の Text はその時点の入力欄の中身、Recording は録音UIが見えているか。
    /// </summary>
    public async Task<VoiceResult> ActAsync(string action)
    {
        if (f.Chat.Core is not { } core)
            return new VoiceResult(false, "webview-not-ready", "", false, "");
        try
        {
            var raw = await core.ExecuteScriptAsync(VoiceScript(action)).ConfigureAwait(true);
            // ExecuteScriptAsync は結果を JSON 文字列で返す。スクリプト側も
            // JSON.stringify した文字列を返すので、二重にほどく。
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            using var doc = JsonDocument.Parse(inner);
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
            bool B(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            return new VoiceResult(B("ok"), S("reason"), S("text"), B("recording"), S("diag"), B("busy"),
                B("pill"), B("hasComposer"), S("summary"));
        }
        catch (Exception ex)
        {
            return new VoiceResult(false, "script-error", "", false, ex.Message);
        }
    }

    static string VoiceScript(string action) =>
        "(() => { const ACTION = " + JsonSerializer.Serialize(action) + ";\n" + VoiceJs + "\n})()";

    // JS 本体。C# の文字列補間とぶつからないよう、素の逐語文字列で持つ。
    internal const string VoiceJs = """
        const rect = el => el.getBoundingClientRect();
        // 計算済みスタイルは一番高い判定なので、子要素の数・文字の形・
        // 矩形のような安い判定を通った要素にだけ当てる。state は
        // 50〜60msごとに走るので、本文全体へ先に vis() を当てると
        // チャットが長いほどそのまま重くなる
        const shown = el => {
          const s = getComputedStyle(el);
          return s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) > 0.05;
        };
        const vis = el => {
          if (!el) return false;
          const r = rect(el);
          return r.width >= 4 && r.height >= 4 && shown(el);
        };
        // 入力欄と録音ピルの参照は文書の間だけ覚える。遷移で文書ごと
        // 消えるので、別の画面の要素を持ち込むことはない。机上テストには
        // window が無いので、その回は document に置く（同じ寿命だ）
        const MEMO = typeof window !== 'undefined' ? window : document;
        const label = el => [
          el.getAttribute('aria-label') || '', el.getAttribute('title') || '',
          el.getAttribute('data-testid') || '', el.getAttribute('data-test-id') || '',
          el.id || '', el.getAttribute('placeholder') || '',
          el.getAttribute('aria-roledescription') || ''
        ].join(' ').trim();
        const shortText = el => (el.innerText || el.textContent || '').trim().replace(/\s+/g, ' ').slice(0, 40);
        const RE = {
          mic: /(microphone|\bmic\b|voice|dictat|speech|record|talk|音声|マイク|録音|話す|聞き取り)/i,
          stop: /(stop|done|finish|confirm|complete|apply|停止|終了|完了|確定|決定|✓|✔)/i,
          cancel: /(cancel|close|discard|dismiss|abort|clear|キャンセル|閉じる|破棄|取り消し|取消|やめる|捨てる|✕|×)/i,
          send: /(^|\b)(send|submit)(\b|$)|送信|送る/i,
          // 生成・タスクの停止。候補には絶対に入れない（2026-12-22に本人の
          // タスク停止を誤爆した）。「停止」だけの aria-label に
          // hatch-composer-stop-button の testid が付く作りなので、
          // composer-stop は名前のどこにあっても当てる。逆に stop-button
          // 一般へは広げない。録音の停止が dictation-stop-button という
          // 名前になった回に、本物の停止まで候補から消える
          task: /(タスク|\btask\b|scheduled|スケジュール|ジョブ|composer-stop|生成.{0,3}停止|回答.{0,3}停止|応答.{0,3}停止|stop generating|stop (the )?(response|answer|task|generation))/i,
          pause: /(pause|一時停止|休止)/i,
          exclude: /(attach|upload|file|image|photo|plus|add|menu|more|model|setting|emoji|gif|camera|screen|share|copy|edit|delete|new chat|history|search|call|phone|通話|電話|添付|ファイル|画像|追加|メニュー|モデル|設定|検索|新規|履歴)/i,
          search: /(search|検索|探す)/i
        };

        function composer() {
          // 一度特定した入力欄は、文書に繋がっていて見えている間は
          // そのまま使う。録音が始まると入力欄はDOMから消えるし、
          // チャットが替わっても節は作り直されるので、参照が死んだ回だけ
          // 探し直せば足りる
          const kept = MEMO.__wakeVoiceComposer;
          if (kept && kept.isConnected && vis(kept)) return kept;
          MEMO.__wakeVoiceComposer = null;
          const cands = [...document.querySelectorAll(
            'textarea, [contenteditable="true"], [contenteditable=""], [role="textbox"], input[type="text"], input:not([type])'
          )].filter(vis);
          let best = null, bestScore = -1e9;
          for (const el of cands) {
            const r = rect(el);
            let s = r.bottom + Math.min(r.width, 700) * 0.6;   // 下にあって幅のあるものが入力欄
            if (el.tagName === 'TEXTAREA') s += 300;
            if (el.isContentEditable) s += 250;
            if (RE.search.test(label(el))) s -= 1500;
            if (r.width < 140) s -= 600;
            if (s > bestScore) { bestScore = s; best = el; }
          }
          MEMO.__wakeVoiceComposer = best;
          return best;
        }
        const textOf = c => !c ? '' : (('value' in c && c.tagName !== 'DIV') ? (c.value || '') : (c.innerText || '')).replace(/​/g, '').trim();

        // 入力欄の近傍だけを候補にする。祖先を6段まで遡った入れ物の中か、
        // 矩形が入力欄から 220px 以内にあるボタン。画面上部のメニュー類を
        // 採点の土俵に乗せないのが肝で、ここを広げると別物を押しうる。
        function nearbyButtons(c) {
          // 候補の範囲は今までどおりで、順序だけ替える。先に入れ物と
          // 距離で絞り、計算済みスタイルは残ったボタンにだけ当てる。
          // チャット本文のボタン（コピーや再生成がメッセージの数だけ
          // ある）へ毎回 vis() を当てていたのが重さの正体だ
          const all = [...document.querySelectorAll('button, [role="button"]')];
          if (!c) return all.filter(b => rect(b).bottom > innerHeight * 0.55).filter(vis);
          const boxes = new Set();
          let n = c;
          for (let i = 0; i < 6 && n; i++) { boxes.add(n); n = n.parentElement; }
          const cr = rect(c);
          return all.filter(b => {
            for (const box of boxes) if (box.contains && box.contains(b)) return true;
            const r = rect(b);
            if (r.width < 4 || r.height < 4) return false;
            const dx = Math.max(cr.left - r.right, r.left - cr.right, 0);
            const dy = Math.max(cr.top - r.bottom, r.top - cr.bottom, 0);
            return dx < 220 && dy < 220;
          }).filter(vis);
        }
        function svgInfo(b) {
          const svg = b.querySelector('svg');
          if (!svg) return { has: false, html: '', paths: [], rects: 0, lines: 0, capsule: false, check: false, cross: false, arrowUp: false, square: false, trash: false };
          const paths = [...svg.querySelectorAll('path')].map(p => p.getAttribute('d') || '');
          const polys = [...svg.querySelectorAll('polyline, polygon')].map(p => p.getAttribute('points') || '');
          const rectEls = [...svg.querySelectorAll('rect')];
          const d = paths.join(' ') + ' ' + polys.join(' ');
          // マイクの筒: 縦長で角の丸い rect（lucide 系）、または半径3前後の弧を
          // 2つ持つ path（feather / 手描き系）。
          let capsule = false, square = false;
          for (const re of rectEls) {
            const w = parseFloat(re.getAttribute('width') || '0'), h = parseFloat(re.getAttribute('height') || '0');
            const rx = parseFloat(re.getAttribute('rx') || '0');
            if (h > w * 1.4 && rx >= w / 2 - 0.6 && w > 0) capsule = true;
            if (w > 6 && Math.abs(w - h) < 1.5 && rx < 3) square = true;
          }
          if (/(a\s*3(\.0)?[ ,]3|a3 3|M\s*12[ ,](1|2)\b[^M]*a)/.test(d) && /(a\s*7|a7|v\s*2\s*a|M\s*19[ ,]10|M\s*5[ ,]10)/.test(d)) capsule = true;
          const check = /(20[ ,]6[^0-9]*9[ ,]17[^0-9]*4[ ,]12|M\s*20[ ,]6\s*L?\s*9[ ,]17|4[ ,]12(\.5)?\s*L?\s*9)/.test(d);
          const cross = /(18[ ,]6[^M]*6[ ,]18|M\s*6[ ,]6[^M]*18[ ,]18|x1="18")/.test(d + svg.innerHTML)
            || (svg.querySelectorAll('line').length === 2 && paths.length === 0);
          const arrowUp = /(12[ ,]19[^M]*12[ ,]5|M\s*12[ ,]19\s*V\s*5|5[ ,]12[^M]*12[ ,]5[^M]*19[ ,]12|m5 12 7-7 7 7|M\s*5[ ,]12\s*l\s*7\s*-7)/i.test(d);
          // ごみ箱: 横棒（M3 6h18 系）と箱。録音中の破棄ボタンがこれだ
          const trash = /(M\s*3[ ,]6\s*h\s*18|3[ ,]6[^M]*21[ ,]6|M\s*19[ ,]6\s*v|8[ ,]6\s*V\s*4|10[ ,]11\s*v\s*6|14[ ,]11\s*v\s*6)/.test(d);
          return { has: true, html: svg.innerHTML.slice(0, 300), paths, rects: rectEls.length,
                   lines: svg.querySelectorAll('line').length, capsule, check, cross, arrowUp, square, trash };
        }
        function describe(b) {
          const r = rect(b), s = svgInfo(b);
          // ボタンの中の文字は ✓ や ↑ のような記号だけ残す。本文の
          // ボタン（スレッドの行やメッセージの操作）が候補に混ざった回に、
          // チャットの中身がログへそのまま出る形にはしない
          const t = shortText(b);
          return `[${label(b) || '-'}|t=${t.length <= 4 ? '"' + t + '"' : t.length + 'chars'}|${Math.round(r.left)},${Math.round(r.top)} ${Math.round(r.width)}x${Math.round(r.height)}`
            + `|pressed=${b.getAttribute('aria-pressed') || '-'}|dis=${!!b.disabled}`
            + `|svg=${s.has ? (s.capsule ? 'mic?' : '') + (s.check ? 'check?' : '') + (s.cross ? 'x?' : '') + (s.arrowUp ? 'up?' : '') + (s.square ? 'sq?' : '') + (s.trash ? 'trash?' : '') + ' p' + s.paths.length + ' r' + s.rects + ' l' + s.lines : 'none'}`
            + `|cls=${(b.className || '').toString().slice(0, 80)}|d=${s.paths.join(' ').slice(0, 160)}]`;
        }
        function scoreMic(b, c) {
          const l = label(b), s = svgInfo(b), r = rect(b);
          if (b.disabled) return -1e9;
          let v = 0;
          if (RE.mic.test(l)) v += 1000;
          if (RE.exclude.test(l)) v -= 900;
          if (RE.send.test(l) || s.arrowUp) v -= 900;
          if (s.capsule) v += 700;
          if (s.has && !shortText(b)) v += 60;          // アイコンだけの丸ボタン
          if (shortText(b).length > 2) v -= 300;
          if (b.getAttribute('aria-pressed') !== null) v += 120;
          if (r.width >= 24 && r.width <= 72 && r.height >= 24 && r.height <= 72) v += 60;
          if (c) {
            const cr = rect(c);
            const d = Math.hypot((r.left + r.right) / 2 - (cr.left + cr.right) / 2, (r.top + r.bottom) / 2 - cr.bottom);
            v += Math.max(0, 160 - d * 0.35);
            if (r.left > cr.left + cr.width * 0.5) v += 50;   // マイクは右側に居るのが通例
          }
          return v;
        }
        function pick(btns, c, scorer, floor) {
          let best = null, bestV = floor;
          for (const b of btns) { const v = scorer(b, c); if (v > bestV) { bestV = v; best = b; } }
          return best ? { el: best, score: Math.round(bestV) } : null;
        }
        const micPick = (btns, c) => pick(btns, c, scoreMic, 300);
        function stopPick(btns, c) {
          return pick(btns, c, b => {
            const l = label(b), s = svgInfo(b);
            if (b.disabled || RE.task.test(l)) return -1e9;
            let v = 0;
            if (RE.stop.test(l)) v += 1000;
            if (b.getAttribute('aria-pressed') === 'true') v += 800;
            if (s.check) v += 700;
            if (s.square && RE.mic.test(l) === false) v += 350;
            // 一時停止は「停止」を含む。ピルに一時停止と停止が並ぶ作りに
            // なった回に、一時停止を押して録音が残る形にはしない
            if (RE.pause.test(l)) v -= 1500;
            if (RE.cancel.test(l) || s.cross || s.trash) v -= 800;
            if (RE.send.test(l) || s.arrowUp) v -= 800;
            if (RE.exclude.test(l)) v -= 800;
            return v;
          }, 300);
        }
        function cancelPick(btns, c) {
          return pick(btns, c, b => {
            const l = label(b), s = svgInfo(b);
            if (b.disabled || RE.task.test(l)) return -1e9;
            let v = 0;
            if (RE.cancel.test(l)) v += 1000;
            if (/(delete|discard|trash|remove|破棄|削除|捨てる)/i.test(l)) v += 1000;
            if (s.trash) v += 700;
            if (s.cross) v += 600;
            if (RE.stop.test(l) || s.check) v -= 800;
            if (RE.send.test(l) || s.arrowUp) v -= 800;
            if (RE.exclude.test(l)) v -= 500;
            return v;
          }, 300);
        }
        function sendPick(btns, c) {
          return pick(btns, c, b => {
            const l = label(b), s = svgInfo(b), r = rect(b);
            if (b.disabled || b.getAttribute('aria-disabled') === 'true') return -1e9;
            let v = 0;
            if (RE.send.test(l)) v += 1000;
            if (s.arrowUp) v += 700;
            if (shortText(b) === '↑' || shortText(b) === '⬆') v += 700;
            if (RE.mic.test(l) || s.capsule) v -= 900;
            if (RE.exclude.test(l) || RE.cancel.test(l)) v -= 700;
            if (c && r.left > rect(c).left + rect(c).width * 0.6) v += 40;
            return v;
          }, 300);
        }
        // 録音UIが出ているか。停止／キャンセルの対、aria-pressed、経過時間の
        // 表示、波形の canvas のどれかで判定する。単独の×（添付の取り消し等）で
        // 録音中と誤判定しないよう、弱い証拠は2つ揃ったときだけ数える。
        //
        // ピルの特定は、2026-12-22に「停止を拾えず録音が残る回」が出たので
        // 門の並びを見直した。候補は今までどおりピルの入れ物の中だけで、
        // タスク系は候補に入れない。広げたのは「ピルと認める」側の寸法と
        // 書式で、押す相手の範囲ではない。前の門で落ちていた形は:
        //   - 入力欄の最大幅（768px前後）まで拡がったピル。幅760で遡りを
        //     打ち切っていたので、窓を広げた回ほど落ちる
        //   - 時刻が 1:00:05 / 0:05.3 / 録音中 0:05 / 1分05秒、全角の
        //     コロン、span に割れた時刻（0 と : と 05 が別の節）
        //   - 新しいチャットで入力欄が画面の真ん中にいる回。時刻が
        //     画面の上から45%より上にいると候補ですらなかった
        //   - 送信もごみ箱も無く、×と✓だけのピル。停止と取り消しの
        //     採点はその形を拾えるのに、ピルの門が先に落としていた
        //   - 生成中に録音した回。生成の停止が同じ入れ物にいると
        //     入れ物ごと落ちて、録音を止める口が無くなっていた
        //   - 時刻の入れ子が深い回（祖先6段まで）と、波形と操作が
        //     2段に並んで高くなったピル（高さ160まで）
        const PILL_MAX_H = 260;
        const pillMaxW = () => Math.max(900, innerWidth * 1.05);
        // 時刻の文字。空白を詰めて全角を半角に寄せてから形を見る。
        // 長さで先に切るので、本文の葉へ正規表現を当てる分は払わない
        function timerText(el) {
          const raw = el.textContent || '';
          if (raw.length > 24) return '';
          return raw.trim().replace(/\s+/g, '')
            .replace(/[０-９]/g, ch => String.fromCharCode(ch.charCodeAt(0) - 0xFEE0))
            .replace(/：/g, ':');
        }
        const isTimerText = t =>
          /^(録音中|録音|recording|listening)?[●•·]?(\d{1,3}:\d{1,2}(:\d{1,2})?(\.\d+)?|\d{1,2}分\d{1,2}秒|\d{1,3}秒)$/i.test(t);
        // 時刻の形をした要素。1回の実行で1回だけ集めて、ピルの特定と
        // 録音の弱い証拠の両方で使う。葉の要素に加えて、葉だけを数個
        // 持つ浅い入れ物も見る（時刻が span に割れている作り）。深い
        // 入れ物の textContent は本文まるごとの連結になるので触らない
        let _timeEls = null;
        function timeEls() {
          if (_timeEls) return _timeEls;
          _timeEls = [];
          for (const el of document.querySelectorAll(
              'span, div, time, output, p, small, [role="timer"]')) {
            const kids = el.children;
            if (kids.length > 5) continue;
            if (kids.length && ![...kids].every(k => k.children.length === 0)) continue;
            if (isTimerText(timerText(el))) _timeEls.push(el);
          }
          return _timeEls;
        }
        // ボタン1つの役どころ。記号だけの文字（✓ ✕ ↑）もラベルと
        // 一緒に見る。本文のボタンの中身はここへ持ち込まない
        function pillRole(b) {
          const t = shortText(b);
          const l = label(b) + ' ' + (t.length <= 3 ? t : ''), i = svgInfo(b);
          return {
            task: RE.task.test(l),
            send: RE.send.test(l) || i.arrowUp,
            cancel: RE.cancel.test(l) || i.trash || i.cross
              || /(delete|discard|trash|remove|破棄|削除|捨てる)/i.test(l),
            stop: !RE.pause.test(l) && (RE.stop.test(l) || i.check
              || (i.square && !RE.mic.test(l))
              || b.getAttribute('aria-pressed') === 'true'),
            pause: RE.pause.test(l),
            exclude: RE.exclude.test(l),
            rec: /(録音|音声入力|record|dictat)/i.test(l),
            shape: i.trash || i.arrowUp || i.check || i.cross || i.square
              || /^[✓✔✕×↑■]$/.test(t),
          };
        }
        // ピルと認める条件は1か所に置く。探す回も覚え書きを確かめる回も
        // 同じだ。タスク系のボタンは、入れ物ごと落とすのではなく候補から
        // 外して減点する。生成中の録音では生成の停止がピルの外側の
        // 入れ物にいるので、減点があれば内側のピルが勝つし、同じ列に
        // 並ぶ作りでも、押す候補はタスク系を除いた分だけに留まる。
        // 入力欄を含む入れ物はピルではない（録音中は入力欄が消えている
        // か、重なっているなら内側にピルだけの入れ物がある）
        function pillButtonsIn(box, timer, c) {
          const tr = rect(timer), cy = (tr.top + tr.bottom) / 2;
          const br = rect(box);
          const near = [...box.querySelectorAll('button, [role="button"]')].filter(vis)
            .filter(b => Math.abs((rect(b).top + rect(b).bottom) / 2 - cy) < 130);
          const roles = new Map(near.map(b => [b, pillRole(b)]));
          const btns = near.filter(b => !roles.get(b).task);
          const tasks = near.length - btns.length;
          const has = k => btns.some(b => roles.get(b)[k]);
          const excludes = btns.filter(b => roles.get(b).exclude).length;
          const canvas = [...box.querySelectorAll('canvas')].some(vis);
          // 役どころの組み合わせ。停止と相方（取り消しか送信）、または
          // 取り消しと送信の間に形の無い停止が1つ挟まる形。文字だけの
          // 「キャンセル／確定」のダイアログを通さないよう、送信か
          // アイコンの形か録音のラベルか波形のどれかも要る
          const combo = (has('stop') && (has('cancel') || has('send') || (btns.length === 2 && excludes === 0)))
            || (has('cancel') && has('send') && btns.length >= 3);
          const evidence = has('send') || has('shape') || has('rec') || canvas;
          const ok = btns.length >= 2 && btns.length <= 6 && combo && evidence
            && !(c && box.contains(c));
          // 証拠の強い入れ物が勝ち、同点なら小さい方。内側の列
          // （破棄と停止だけ）より送信まで入ったピルが先に来て、
          // 生成の停止や添付類まで含んだ外側は減点で後ろへ下がる
          const score = (has('stop') ? 300 : 0) + (has('cancel') ? 300 : 0)
            + (has('send') ? 200 : 0) + (has('rec') ? 150 : 0)
            + (canvas ? 100 : 0) + btns.filter(b => roles.get(b).shape).length * 40
            - tasks * 250 - excludes * 200 - Math.max(0, btns.length - 4) * 60
            - br.height * 0.4 - br.width * 0.02;
          return { btns, ok, score, tasks, excludes, canvas,
            roles: ['stop','cancel','send','rec','shape'].filter(has).join('+') || '-' };
        }
        // 空振りの要約に使う分だけ、走査の途中で数えておく。要約の
        // 文字列は空振りの回にしか組まないので、ポーリングは重くならない
        let _pillStats = { timers: 0, tried: 0, near: null, cached: false };
        function recordingBox(c) {
          // 覚え書きがある回は、その入れ物の中だけを確かめ直す。時刻が
          // 時刻の形のままで、入れ物がピルの寸法と条件を今も満たすなら、
          // 本文は一切走査しない。中身は毎回読み直すので、公式側が
          // ボタンを作り直したり、生成の停止が後から同じ入れ物へ
          // 現れたりしても追いつく（タスク系はその場で候補から外れる）。
          // 時刻の書式は録音の途中で変わりうる（59秒から1分、1時間）ので、
          // 覚え書きの確認も探す回と同じ isTimerText を通す
          const kept = MEMO.__wakeVoicePill;
          if (kept) {
            const { timer, box } = kept;
            if (timer.isConnected && box.isConnected && box.contains(timer)
                && isTimerText(timerText(timer))
                && vis(timer) && rect(timer).top > innerHeight * 0.2
                && rect(box).width <= pillMaxW() && rect(box).height <= PILL_MAX_H) {
              const again = pillButtonsIn(box, timer, c);
              if (again.ok) { _pillStats = { timers: 1, tried: 1, near: null, cached: true };
                return again.btns; }
            }
            MEMO.__wakeVoicePill = null;
          }
          // 「1:10」のようなメッセージの時刻も同じ形をしている。最初に
          // 見つけたものを掴むと、そちらの入れ物にはボタンが無くて
          // 空振りする（2026-12-22実機で実際にそうなった）。候補を全部
          // 試して、入れ物の証拠と時刻の位置で一番確かなものを採る。
          // 時刻の位置は上から20%より下だけ見る。新しいチャットの
          // 入力欄は真ん中にいて、見出しの時計のようなものは上端にいる
          const timers = timeEls().filter(el =>
            rect(el).top > innerHeight * 0.2 && vis(el));
          _pillStats = { timers: timers.length, tried: 0, near: null, cached: false };
          let best = null;
          for (const timer of timers) {
            let n = timer.parentElement;
            for (let i = 0; i < 12 && n; i++) {
              // ピルは横長で薄い。画面全体まで遡ると、同じ高さにいる
              // 別物が候補に混ざる。高さが門を超えたら、それより外は
              // もっと高いのでここで止める
              const r = rect(n);
              if (r.height > PILL_MAX_H || r.width > pillMaxW()) break;
              if (r.width >= 40 && r.height >= 16) {
                const here = pillButtonsIn(n, timer, c);
                _pillStats.tried++;
                // 一番惜しかった入れ物を覚えておく。空振りの要約で
                // 「ボタン6個で役どころが足りなかった」まで分かれば、
                // 次の直しは実物を見ずに決められる
                if (!_pillStats.near || here.score > _pillStats.near.score)
                  _pillStats.near = { ...here, w: Math.round(r.width),
                    h: Math.round(r.height), top: Math.round(rect(timer).top) };
                const total = here.score + (rect(timer).top / Math.max(1, innerHeight)) * 60;
                if (here.ok && (!best || total > best.total))
                  best = { btns: here.btns, box: n, timer, total };
              }
              n = n.parentElement;
            }
          }
          if (!best) return null;
          MEMO.__wakeVoicePill = { timer: best.timer, box: best.box };
          return best.btns;
        }
        // 空振りした回の画面の要約。候補の数とUIのラベル、ピルと
        // 入力欄の有無、一番惜しかった入れ物までで、チャット本文も
        // 題名も入れない（title 属性は題名が入る要素があるので見ない）。
        // 組むのは空振りと summary の回だけで、state のポーリングでは
        // 近傍のボタンを集めるところまで進まない
        function missSummary(c, pillBtns, btnsOf) {
          const safe = b => [b.getAttribute('aria-label') || '',
            b.getAttribute('data-testid') || '', b.getAttribute('role') || '']
            .join(' ').trim().slice(0, 48) || '-';
          const near = btnsOf();
          const n = _pillStats.near;
          return `pill=${pillBtns ? pillBtns.length : 0} composer=${c ? 1 : 0}`
            + ` timers=${_pillStats.timers} boxes=${_pillStats.tried}`
            + (_pillStats.cached ? ' cached=1' : '')
            + (n ? ` near=btns${n.btns.length}/task${n.tasks}/ex${n.excludes}`
                 + `/${n.roles}/${n.w}x${n.h}@${n.top}${n.canvas ? '/canvas' : ''}` : ' near=none')
            + ` vh=${innerHeight} nearby=${near.length}`
            + ` taskNearby=${near.filter(b => RE.task.test(label(b))).length}`
            + ' labels=[' + near.slice(0, 12).map(safe).join(' | ') + ']'
            + (pillBtns ? ' pillLabels=[' + pillBtns.map(safe).join(' | ') + ']' : '');
        }
        function recordingState(c, btns) {
          let strong = false, weak = 0; const why = [];
          const pressed = btns.find(b => b.getAttribute('aria-pressed') === 'true');
          if (pressed) { strong = true; why.push('pressed:' + label(pressed)); }
          const st = stopPick(btns, c), ca = cancelPick(btns, c);
          if (st && ca && st.el !== ca.el) { strong = true; why.push('stop+cancel'); }
          else if (st && RE.stop.test(label(st.el))) { strong = true; why.push('stop-label'); }
          const scope = c && c.closest('form') ? c.closest('form') : document.body;
          const near = el => { if (!c) return rect(el).bottom > innerHeight * 0.5;
            const r = rect(el), cr = rect(c); return Math.abs(r.top - cr.top) < 260 && r.left < cr.right + 220 && r.right > cr.left - 220; };
          // 時刻の一覧はピル探しで集めた分を使う。フォームの中に限る
          // 決まりは contains でそのまま保ち、vis() は近くにいる
          // 時刻にだけ当てる
          for (const el of timeEls()) {
            if (scope !== document.body && !scope.contains(el)) continue;
            if (near(el) && vis(el)) {
              weak++; why.push('timer:' + (el.textContent || '').trim()); break;
            }
          }
          for (const el of document.querySelectorAll('canvas')) {
            if (vis(el) && near(el) && rect(el).height < 120) { weak++; why.push('canvas'); break; }
          }
          if (btns.some(b => /(recording|listening|録音中|聞き取り中|話してください)/i.test(label(b) + ' ' + shortText(b)))) {
            strong = true; why.push('rec-label');
          }
          return { recording: strong || weak >= 2, why: why.join(',') };
        }
        function pressKey(el, key, code) {
          const t = el || document.activeElement || document.body;
          for (const type of ['keydown', 'keypress', 'keyup'])
            t.dispatchEvent(new KeyboardEvent(type, { key, code, bubbles: true, cancelable: true }));
        }
        function clearComposer(c) {
          if (!c) return false;
          c.focus();
          if (c.isContentEditable) {
            const sel = getSelection(); sel.selectAllChildren(c);
            document.execCommand('delete');
            if (textOf(c)) { c.textContent = ''; }
          } else {
            const proto = c.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
            setter.call(c, '');
          }
          c.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'deleteContentBackward' }));
          c.dispatchEvent(new Event('change', { bubbles: true }));
          return !textOf(c);
        }

        // 文字起こしの最中か。入力欄の近くで回っているもの・処理中の印を探す。
        // これを見ないと、認識が数秒かかった回に「空だった」と早合点する。
        function busyState(c) {
          const cr = c ? rect(c) : null;
          const nearRect = r => cr ? Math.abs(r.top - cr.top) < 300 : r.bottom > innerHeight * 0.45;
          for (const el of document.querySelectorAll(
              '[aria-busy="true"], [role="progressbar"], [class*="animate-spin"], [class*="spinner"], [class*="loading"], [class*="transcrib"]')) {
            const r = rect(el);
            if (r.width >= 4 && r.height >= 4 && nearRect(r) && shown(el)) return true;
          }
          // ボタンは本文の分だけあるので、位置で絞ってから文字と
          // 計算済みスタイルを見る。innerText はレイアウトを確定させる
          // ので、遠くのボタンへ当てる分も同じくらい高い
          return [...document.querySelectorAll('button')].some(b => {
            const r = rect(b);
            return r.width >= 4 && r.height >= 4 && nearRect(r)
              && /(transcrib|processing|文字起こし|変換中|処理中)/i.test(label(b) + ' ' + shortText(b))
              && shown(b);
          });
        }
        const c = composer();
        // 近傍のボタンは要る回にだけ集める。ピルが出ている間の state は
        // 録音中だとそれだけで分かるので、本文のボタンを一切触らない。
        // 押す回と probe は診断に候補の一覧が要るので、今までどおり集まる
        let _btns = null;
        const btnsOf = () => _btns || (_btns = nearbyButtons(c));
        // ピルは1回だけ探す。以前は判定と停止／取り消しで同じ走査を
        // 繰り返し、ピルがある回にも本文全体の時刻走査までやっていた
        const pillBtns = recordingBox(c);
        const rec = pillBtns
          ? { recording: true, why: 'rec-box' }
          : recordingState(c, btnsOf());
        const out = (ok, reason, extra) => JSON.stringify({
          ok, reason, text: textOf(c), recording: rec.recording, busy: busyState(c),
          pill: !!pillBtns, hasComposer: !!c,
          // 画面の要約は空振りと summary の回だけ。state は50msごとに
          // 走るので、そこへ候補集めを持ち込まない。呼び側が「様子が
          // おかしい」と決めた回は summary で明示して取る
          summary: ACTION === 'summary' || (!ok && ACTION !== 'state')
            ? missSummary(c, pillBtns, btnsOf) : '',
          // 状態のポーリングで候補の一覧まで組み立てない。診断は
          // 押す回と probe のときだけで足りる
          diag: ACTION === 'state' ? '' :
            `url=${location.href.slice(0, 90)} composer=${c ? c.tagName + ' ' + Math.round(rect(c).left) + ',' + Math.round(rect(c).top) + ' ' + Math.round(rect(c).width) + 'x' + Math.round(rect(c).height) + ' ph="' + (c.getAttribute('placeholder') || c.getAttribute('aria-label') || '') + '"' : 'none'}`
            + ` vh=${innerHeight} rec=${rec.recording}(${rec.why}) ${extra || ''} btns=` + btnsOf().map(describe).join(' ')
        });

        if (ACTION === 'state') return out(!!c, c ? 'ok' : 'no-composer');
        if (ACTION === 'summary') return out(true, 'summary');
        if (ACTION === 'probe') {
          const m = micPick(btnsOf(), c), s = sendPick(btnsOf(), c);
          return out(!!c, c ? 'ok' : 'no-composer',
            `mic=${m ? m.score + ' ' + describe(m.el) : 'none'} send=${s ? s.score : 'none'}`);
        }
        if (ACTION === 'start') {
          if (pillBtns) return out(true, 'already-recording');
          const m = micPick(btnsOf(), c);
          if (!m) return out(false, c ? 'no-mic-button' : 'no-composer');
          if (c) c.focus();
          m.el.click();
          return out(true, 'mic-clicked', `score=${m.score} ${describe(m.el)}`);
        }
        if (ACTION === 'stop') {
          const rb = pillBtns;
          if (rb) {
            const st = stopPick(rb, c);
            if (st) { st.el.click(); return out(true, 'stop-clicked', `box=${rb.length} score=${st.score} ${describe(st.el)}`); }
            // ラベルも形も拾えない作り。録音UIの中身は破棄・停止・送信の
            // 3つなので、破棄と送信を除いて残ったものが停止だ。一時停止と
            // 添付類も除く。除いた残りが2つ以上ある回は決められないので
            // 押さない（ピルの中でも当てずっぽうはしない）
            const rest = rb.filter(b => { const r = pillRole(b);
              return !b.disabled && !r.task && !r.send && !r.cancel
                && !r.pause && !r.exclude; });
            if (rest.length === 1) { rest[0].click(); return out(true, 'stop-clicked', `box=${rb.length} by-elimination ${describe(rest[0])}`); }
            return out(false, 'no-stop-in-recording-box', `box=${rb.length} rest=${rest.length} ` + rb.map(describe).join(' '));
          }
          // ピルの外の「停止」は絶対に押さない。生成の停止
          // （hatch-composer-stop-button）が入力欄の真横に居て、
          // 2026-12-22の実機でも候補に上がった。トグル式のマイクだけは、
          // 押されている印がある回に限って戻してよい
          const m = micPick(btnsOf(), c);
          if (m && m.el.getAttribute('aria-pressed') === 'true') {
            m.el.click(); return out(true, 'mic-toggle-clicked', `score=${m.score} ${describe(m.el)}`);
          }
          return out(false, 'no-stop-button');
        }
        if (ACTION === 'cancel') {
          const rb = pillBtns;
          if (rb) {
            const ca = cancelPick(rb, c);
            if (ca) { ca.el.click(); return out(true, 'cancel-clicked', `box=${rb.length} score=${ca.score} ${describe(ca.el)}`); }
            // 停止と同じ消去法をこちらにも置く。破棄のアイコンが変わって
            // 形で拾えない回に、長押しの取り消しだけが効かない形にしない
            const rest = rb.filter(b => { const r = pillRole(b);
              return !b.disabled && !r.task && !r.send && !r.stop
                && !r.pause && !r.exclude; });
            if (rest.length === 1) { rest[0].click(); return out(true, 'cancel-clicked', `box=${rb.length} by-elimination ${describe(rest[0])}`); }
            return out(false, 'no-cancel-in-recording-box', `box=${rb.length} rest=${rest.length} ` + rb.map(describe).join(' '));
          }
          // ピルが無ければ録音は立っていない。外の×や閉じるを推測で
          // 押さず、そのまま成功として戻す（後始末の確認は呼び側）
          return out(true, 'no-pill');
        }
        if (ACTION === 'send') {
          if (!c) return out(false, 'no-composer');
          if (!textOf(c)) return out(false, 'empty');
          const s = sendPick(btnsOf(), c);
          if (s) { s.el.click(); return out(true, 'send-clicked', `score=${s.score} ${describe(s.el)}`); }
          c.focus(); pressKey(c, 'Enter', 'Enter');
          return out(true, 'enter-sent');
        }
        if (ACTION === 'clear') {
          if (!c) return out(false, 'no-composer');
          return out(clearComposer(c), 'cleared');
        }
        return out(false, 'unknown-action');
        """;

    /// <summary>
    /// 入力欄の中身を指定した本文へ置き換えて、読み戻して確かめる。
    /// 合言葉を落とした本文へ印と状態を付けたものを書く分で、
    /// 保守的な作りにしてある（なっていなければ戻す）。
    /// </summary>
    public async Task<(bool Ok, string Reason)> SetTextAsync(string wanted, string restore)
    {
        if (f.Chat.Core is not { } core) return (false, "webview-not-ready");
        try
        {
            var script = "(() => { const WANTED = " + JsonSerializer.Serialize(wanted)
                         + "; const RESTORE = " + JsonSerializer.Serialize(restore) + ";\n"
                         + SetTextJs + "\n})()";
            var raw = await core.ExecuteScriptAsync(script).ConfigureAwait(true);
            var inner = JsonSerializer.Deserialize<string>(raw) ?? "";
            using var doc = JsonDocument.Parse(inner);
            var root = doc.RootElement;
            return (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
                root.TryGetProperty("reason", out var reason) ? reason.GetString() ?? "" : "");
        }
        catch (Exception ex)
        {
            return (false, "script-error: " + ex.Message);
        }
    }

    const string SetTextJs = """
        const vis = el => {
          if (!el) return false;
          const r = el.getBoundingClientRect();
          if (r.width < 4 || r.height < 4) return false;
          const s = getComputedStyle(el);
          return s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) > 0.05;
        };
        function composer() {
          const cands = [...document.querySelectorAll(
            'textarea, [contenteditable="true"], [contenteditable=""], [role="textbox"]'
          )].filter(vis);
          let best = null, bestScore = -1e9;
          for (const el of cands) {
            const r = el.getBoundingClientRect();
            let s = r.bottom + Math.min(r.width, 700) * 0.6;
            if (el.tagName === 'TEXTAREA') s += 300;
            if (el.isContentEditable) s += 250;
            if (r.width < 140) s -= 600;
            if (s > bestScore) { bestScore = s; best = el; }
          }
          return best;
        }
        const textOf = c => !c ? '' : (('value' in c && c.tagName !== 'DIV') ? (c.value || '') : (c.innerText || '')).replace(/​/g, '');
        function write(c, text) {
          c.focus();
          if (c.isContentEditable) {
            const sel = getSelection(); sel.selectAllChildren(c);
            if (!document.execCommand('insertText', false, text)) c.textContent = text;
          } else {
            const proto = c.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
            setter.call(c, text);
          }
          c.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));
          c.dispatchEvent(new Event('change', { bubbles: true }));
        }
        const c = composer();
        if (!c) return JSON.stringify({ ok: false, reason: 'no-composer' });
        write(c, WANTED);
        const now = textOf(c);
        // 改行の扱いは向こう次第なので、印と本文の頭が揃っているかで見る
        const head = WANTED.slice(0, 24);
        if (now.includes(head)) return JSON.stringify({ ok: true, reason: 'written' });
        write(c, RESTORE);
        return JSON.stringify({ ok: false, reason: 'verify-failed-restored' });
        """;
}
