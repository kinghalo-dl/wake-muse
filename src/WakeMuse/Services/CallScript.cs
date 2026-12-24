using System.Text.Json;

namespace WakeMuse.Services;

/// <summary>
/// muse.ai の画面で通話ボタンと通話カードを探し、カードの外枠をCSSで
/// 消してアバターだけを中央へ拡げるJS。アバターが見つからない回は、
/// 今までのカード表示へ落とす（通話が成立しているのに画面が真っ黒、が
/// 一番悪い）。セレクタ・語彙・寸法・重み・足切りは外部定義（D）から来る
/// データで、採点の計算・門・CSS はここ（アプリ側）に固定する。
/// 通話そのものは公式のまま。ボタンは見えなくてもDOMに残し、終了と
/// マイクはこちらから公式のボタンを押す。ミュート状態は公式の表示
/// （aria-label / aria-pressed）から読み、読めない回だけこちらで押した
/// 回数で数える。
/// アバターが静止画に見えた実機回（2026-12-20、掴んでいたのは ready な
/// video）を受け、こちらが再生を止めうる経路（カードの再親付け）を
/// その場で戻し、既存の apply の周期で「フレームが実際に変わっているか」
/// を測って診断に残す。要素を掴んだ事実だけでは、止まっているのか、
/// 再生されているのに絵が静止なのか、別の要素が動いているのか割れない。
/// </summary>
internal static class CallScript
{
    /// <summary>
    /// CallScript のJSに、動作・引数・定義を付けて1本にする。右の通話と
    /// 左のチャット（hide-phone）が同じ組み立てを使うので、定義の渡し方が
    /// 片方だけ古くなる形にはならない。
    /// </summary>
    internal static string Build(string defsJson, string action, double zoom, bool muted,
        bool guard, string chatId)
    {
        var parms = JsonSerializer.Serialize(new { zoom, muted, guard, chatId });
        return "(() => { const ACTION = " + JsonSerializer.Serialize(action)
            + "; const P = " + parms + "; const D = " + defsJson + ";\n"
            + Js + "\n})()";
    }

    /// <summary>
    /// 指定IDのチャットの名前候補を、確からしい順に集める。P.chatId と
    /// 定義（D）を読む。2026-12-20 に実機のDOMを実際に見て作り直した。
    /// 前の版が探していた「IDを含むリンク」はこの画面に1つも無く
    /// （リンク自体がホームへの1件だけ）、サイドバーの一覧は
    /// div[data-testid="hatch-thread-row"][role="button"] で、行にも
    /// 中にもスレッドIDが入っていない。document.title も「チャット — Muse」
    /// のままで、埋め込みスクリプトに題名は無かった。だから名前とIDを
    /// 結び付けられるのは「今いるURLがそのID」という事実だけで、
    /// 別の画面にいる回は無理に取らない。
    /// 1) 狭い窓の見出し（hatch-chat-switcher-trigger）の中の title 属性。
    ///    940幅（画面907）でも出ていて、題名そのものが入っている。
    ///    ボタン全体の文字には「未読のチャット」などが続くので使わない。
    /// 2) 広い窓のサイドバーで今いる行（aria-current="page"）の title 属性。
    ///    広い窓では見出しのボタン自体が出ない。1と2は幅で入れ替わる。
    /// 3) IDそのものを含むリンク。実機では無かったが、作りが戻った回に
    ///    IDで結び付いた候補として残す。
    /// 4) ページ題名。今いるURLがそのIDのときだけ。
    /// 1と2と4はURLがそのIDのときだけ採る。別のチャットの名前を
    /// 保存済みIDの名前として覚えるくらいなら、短縮IDのままの方がいい。
    /// 見出し要素は本文の見出しと取り違えるので使わない。候補の採否は
    /// CallChatText（Core）が決める。
    /// </summary>
    internal const string TitleJs = """
        const id = (P.chatId || '').toLowerCase();
        const out = [];
        if (id) {
          // 定義のキャッシュが旧版（この鍵が無い）でも動くよう、実機で
          // 確かめた値を既定に置く。定義に鍵があれば定義が勝つ
          const SEL = {
            chatSwitcher: '[data-testid="hatch-chat-switcher-trigger"]',
            currentThreadRow: '[data-testid="hatch-thread-row"][aria-current="page"]',
            ...((typeof D !== 'undefined' && D.selectors) || {}) };
          const here = decodeURIComponent(location.href).toLowerCase().includes(id);
          // title 属性が題名そのもの。切り詰められた表示文字ではなく
          // そちらを先にし、表示文字は後ろの受け皿に回す
          const fromTitled = root => {
            const titled = [...root.querySelectorAll('[title]')];
            for (const el of titled) out.push(el.getAttribute('title') || '');
            for (const el of titled) out.push(el.textContent || '');
          };
          const safeAll = sel => { try { return [...document.querySelectorAll(sel)]; }
            catch (_) { return []; } };
          if (here) {
            for (const el of safeAll(SEL.chatSwitcher)) fromTitled(el);
            // 今いる行が複数ある作りになったら、どれか決められないので採らない
            const rows = safeAll(SEL.currentThreadRow);
            if (rows.length === 1) fromTitled(rows[0]);
          }
          for (const a of document.querySelectorAll('a[href]')) {
            let href = '';
            try { const u = new URL(a.href);
              if (u.origin !== location.origin) continue;
              href = decodeURIComponent(a.href).toLowerCase();
            } catch (_) { continue; }
            if (!href.includes(id)) continue;
            out.push(a.getAttribute('title') || '', a.innerText || '',
              a.textContent || '', a.getAttribute('aria-label') || '');
          }
          if (here) out.push(document.title || '');
        }
        return JSON.stringify(out);
        """;

    internal const string Js = """
        const Z = P.zoom || 1, dip = v => v / Z;
        // P.now は机上フィクスチャが時間を進めるための口。実機では来ない
        const NOW = typeof P.now === 'number' ? P.now : Date.now();
        window.__wakeMuted = !!P.muted;
        window.__wakeGuard = !!P.guard;
        // 重み・寸法・足切りは定義データが正。ここの既定値は、定義のキャッシュが
        // 旧版のまま（アバター用の鍵が無い）回に NaN で機能ごと死なないための
        // 受け皿で、定義に鍵があれば定義が勝つ。
        const DIM = { avatarMinDip: 48, avatarMinAreaRatio: 0.1, avatarMinHeightRatio: 0.22,
          ...(D.dimensions || {}) };
        const W = { avatarVideo: 600, avatarCanvas: 400, avatarImage: 350, avatarAreaRatio: 600,
          avatarLabel: 350, avatarReady: 100, avatarOffCenter: -200, avatarDimmed: -600,
          muteLabel: 1000, muteEndOrSpeaker: -900, muteMiddle: 200, muteRed: -600,
          muteOnlyRemaining: 600, ...(D.weights || {}) };
        const TH = { avatarMinScore: 400, muteMinScore: 400, avatarDarkMaxLuminance: 40,
          ...(D.thresholds || {}) };
        const SEL = { avatarCandidates: 'video, canvas, img', ...(D.selectors || {}) };
        const RE = {};
        for (const k in D.vocabulary) { try { RE[k] = new RegExp(D.vocabulary[k], 'i'); } catch (_) { RE[k] = /$^/; } }
        RE.avatar ||= /(avatar|profile|character|jolly)/i;
        RE.unmuteAction ||= /(unmute|turn on (the )?mic|enable (the )?mic|ミュート.{0,3}解除|消音.{0,3}解除|マイク.{0,4}(オン|有効|入れる|つける))/i;
        RE.muteAction ||= /(\bmute\b|turn off (the )?mic|disable (the )?mic|ミュート|消音|マイク.{0,4}(オフ|無効|切る|消す))/i;
        const phoneSvgRe = new RegExp('(' + (D.svgSignatures.phonePaths || []).join('|') + ')');

        // 左のチャット（hide-phone）には遷移ガードを入れない。左は読み直しも
        // 遷移も本人の自由で、通話は右のページの中にある
        if (!window.__wakeGuardInstalled && ACTION !== 'hide-phone' && ACTION !== 'show-phone' && ACTION !== 'phone-log') {
          window.__wakeGuardInstalled = true;
          document.addEventListener('click', e => {
            // 通話中は遷移の入口（上端の帯・下端のタブ帯・リンク・戻る）を止める。
            // 音声接続はこのページの中にあるので、遷移で切れる作りがあり得る。
            if (!window.__wakeGuard || !e.isTrusted) return;
            const ours = e.target.closest && (e.target.closest('[data-wake-card]')
              || (window.__wakeCardHint && e.target.closest(window.__wakeCardHint)));
            const bands = window.__wakeBands || [56, 70];
            if (!ours && (e.clientY < bands[0] || e.clientY > innerHeight - bands[1])) {
              e.preventDefault(); e.stopPropagation(); return;
            }
            const a = e.target.closest && e.target.closest('a[href]');
            if (a && a.href) {
              try { const u = new URL(a.href);
                if (u.origin === location.origin && u.pathname === location.pathname && u.search === location.search) return;
              } catch (_) { return; }
              e.preventDefault(); e.stopPropagation();
            }
          }, true);
        }
        window.__wakeBands = [DIM.navTopBandPx, DIM.navBottomBandPx];
        window.__wakeCardHint = SEL.callCardClassHint || null;

        const rect = el => el.getBoundingClientRect();
        // 計算済みスタイルは一番高い判定なので、矩形の条件を通った
        // 要素にだけ当てる（電話の候補は位置と形で先に絞れる）
        const shown = el => { const s = getComputedStyle(el);
          return s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) > 0.05; };
        const vis = el => { if (!el) return false; const r = rect(el);
          return r.width >= 4 && r.height >= 4 && shown(el); };
        const label = el => [el.getAttribute('aria-label')||'', el.getAttribute('title')||'',
          el.getAttribute('data-testid')||'', el.id||''].join(' ').trim();
        const shortText = el => (el.innerText||el.textContent||'').trim().replace(/\s+/g,' ').slice(0,40);
        const isOurs = el => el.id === 'wake-backdrop' || el.id === 'wake-style';
        const rnd = v => Math.round(v);
        // 自分で隠した要素かどうか。隠した公式ボタンも押せなければ通話を
        // 切れないので、候補から落とす判定は vis() だけでは足りない。
        const hiddenByUs = el => !!(el.closest && el.closest('[data-wake-hidden]'));
        const isRed = b => { const bg = getComputedStyle(b).backgroundColor.match(/\d+(\.\d+)?/g)?.map(Number) || [];
          return bg[0] > 150 && bg[1] < 110 && bg[2] < 110; };

        // 通話1回分の覚え書き。カード要素が入れ替わったら捨てて作り直す。
        function callState(card) {
          let s = window.__wakeCall;
          if (!s || s.card !== card) {
            s = { card, mode: '', diag: '', buttons: '', avatarScore: 0, avatarW: 0, avatarH: 0,
              screen: false, sample: '-', muted: null, muteSource: '-', mutePresses: 0,
              inventory: [], known: null, lastPickAt: 0, tracks: new Map(), shown: new Map(),
              verdictAt: new Map(),
              pending: null, switchNote: '', move: '-', motion: null,
              playEl: null, playAt: -1e9, playTries: 0, playResult: '' };
            window.__wakeCall = s;
          }
          // スクリプトだけが新しくなった回に、古い形の状態で落ちないように
          s.inventory ||= []; s.tracks ||= new Map(); s.shown ||= new Map();
          s.verdictAt ||= new Map();
          return s;
        }

        function composer() {
          let best = null, bestV = 0;
          for (const el of document.querySelectorAll(SEL.composer)) {
            if (!vis(el)) continue; const r = rect(el);
            let v = r.bottom + Math.min(r.width, 700) * 0.6;
            if (RE.search.test(label(el))) v -= 1500;
            if (r.width < 140) v -= 600;
            if (v > bestV) { bestV = v; best = el; }
          }
          return best;
        }
        function phoneCandidates() {
          // 上端の丸いボタンという形で先に絞る。本文のボタン全部へ
          // 計算済みスタイルを当てると、遷移待ちの probe（120〜400ms
          // ごと）がチャットの長さの分だけ重くなる
          return [...document.querySelectorAll(SEL.buttons)].filter(b => {
            if (isOurs(b)) return false; const r = rect(b);
            return r.top < Math.min(dip(DIM.phoneTopLimitDip), innerHeight * 0.3) && r.bottom > 0
              && r.width >= Math.max(4, dip(DIM.phoneMinDip)) && r.width <= dip(DIM.phoneMaxDip)
              && r.height >= Math.max(4, dip(DIM.phoneMinDip)) && r.height <= dip(DIM.phoneMaxDip)
              && shown(b);
          });
        }
        function scorePhone(b) {
          const l = label(b), r = rect(b); if (b.disabled) return -1e9;
          let v = 0;
          if (RE.call.test(l)) v += W.phoneCallLabel;
          if (RE.exclude.test(l)) v += W.phoneExcludeLabel;
          const svg = b.querySelector('svg');
          if (svg && !shortText(b)) v += W.phoneSvgNoText;
          if (svg) { const d = [...svg.querySelectorAll('path')].map(p => p.getAttribute('d')||'').join(' ');
            if ((d.match(/[aA]/g)||[]).length >= 2) v += W.phoneArcs;
            if (phoneSvgRe.test(d)) v += W.phoneSvgSignature; }
          if (Math.abs(r.width - r.height) < dip(8)) v += W.phoneSquare;
          v += Math.max(0, (r.left / Math.max(1, innerWidth)) * W.phoneRight);
          v -= Math.max(0, r.top - dip(30)) * 0.4;
          return v;
        }
        // ラベルが通話語彙に合う候補。無効でも残す。無効な「通話」を
        // 点数から外すと、隣の丸いアイコンが繰り上がって押される
        function labeledPhone() {
          return phoneCandidates().filter(b => RE.call.test(label(b)));
        }
        function pickPhone() {
          const labeled = labeledPhone();
          // 一致候補がある回は、その中だけを見る。無効なら押さない
          const pool = labeled.length ? labeled : phoneCandidates();
          let best = null, bestV = TH.phoneMinScore;
          for (const b of pool) { const v = scorePhone(b); if (v > bestV) { bestV = v; best = b; } }
          return best ? { el: best, score: Math.round(bestV) } : null; }
        // 記録用の内訳。scorePhone と同じ項目を並べるだけで、点数には使わない
        function phoneParts(b) {
          const l = label(b), r = rect(b);
          if (b.disabled) return 'disabled';
          const parts = [];
          if (RE.call.test(l)) parts.push('label:' + W.phoneCallLabel);
          if (RE.exclude.test(l)) parts.push('exclude:' + W.phoneExcludeLabel);
          const svg = b.querySelector('svg');
          if (svg && !shortText(b)) parts.push('svg:' + W.phoneSvgNoText);
          if (svg) { const d = [...svg.querySelectorAll('path')].map(p => p.getAttribute('d')||'').join(' ');
            if ((d.match(/[aA]/g)||[]).length >= 2) parts.push('arcs:' + W.phoneArcs);
            if (phoneSvgRe.test(d)) parts.push('sig:' + W.phoneSvgSignature); }
          if (Math.abs(r.width - r.height) < dip(8)) parts.push('square:' + W.phoneSquare);
          parts.push('right:' + Math.round(Math.max(0, (r.left / Math.max(1, innerWidth)) * W.phoneRight)));
          parts.push('top:-' + Math.round(Math.max(0, r.top - dip(30)) * 0.4));
          return parts.join(',');
        }

        // ── 左のチャットの電話ボタンを隠す（通話の間だけ） ──
        // 右は通話中に同じチャットをもう1枚開いたもので、公式の電話ボタンも
        // そのまま出る（実機で確認済み。通話中も aria-label="通話" の36x36が
        // 上端の右にいて、押すと通話が終わる）。右を見てるつもりで触ると
        // 切れるので、右のWebViewでだけ消す。探し方は通話開始とまったく同じ
        // pickPhone() で、新しいセレクタは持たない。公式側が変わって定義を
        // 直した回に、片方だけ直る形にしないためだ。
        // 消し方は印＋CSSで、監視が作り直しに追いつく。1回きりの
        // display:none では、公式側が節を差し替えた瞬間に戻ってくる。
        // 見つからない回は何もしない（今までどおり見えるだけで、チャットは
        // 壊れない）。
        function isPhoneish(b) {
          // 位置と形だけでは隠さない。上端には「その他のオプション」のような
          // 丸いアイコンも並んでいて、採点の足切りを少し超える回があり得る。
          // 隠すのは、ラベルか受話器のSVGのどちらかで電話だと分かる回だけ。
          // 通話開始の方は今までどおり採点だけで押す（門は別にある）
          if (RE.call.test(label(b))) return true;
          const svg = b.querySelector('svg');
          return !!(svg && phoneSvgRe.test(
            [...svg.querySelectorAll('path')].map(x => x.getAttribute('d') || '').join(' ')));
        }
        function hidePhoneOnce() {
          if (window.__wakePhoneHideOff) return 'shown';
          try {
            if (!document.getElementById('wake-phone-hide-style')) {
              const st = document.createElement('style');
              st.id = 'wake-phone-hide-style';
              st.textContent = '[data-wake-phone-hidden]{display:none !important;}';
              (document.head || document.documentElement || document.body)?.appendChild(st);
            }
            const marked = document.querySelector('[data-wake-phone-hidden]');
            if (marked) {
              // 隠した後は探し直さない。電話が見えなくなった画面で pickPhone()
              // を回すと、次点の丸いアイコンが「電話」に繰り上がる余地がある。
              // 節が別の用事に使い回された回だけ印を外して探し直す
              if (isPhoneish(marked)) { window.__wakePhoneMissAt = 0; return 'hidden (marked)'; }
              marked.removeAttribute('data-wake-phone-hidden');
            }
            const p = pickPhone();
            if (!p || !isPhoneish(p.el)) {
              // 見つからなかった時刻を残す。監視の通知はチャットの
              // 描き替えのたびに来るので、電話がまだ無い読み込みの間や
              // 正体不明のアイコンしか無い画面では、そのたびに全ボタンの
              // 採点を回す形になっていた
              window.__wakePhoneMissAt = Date.now();
              return p ? 'not phoneish score=' + p.score : 'not found';
            }
            window.__wakePhoneMissAt = 0;
            p.el.setAttribute('data-wake-phone-hidden', '1');
            return 'hidden score=' + p.score;
          } catch (_) { return 'error'; }
        }
        function installPhoneHide() {
          const first = hidePhoneOnce();
          if (window.__wakePhoneHideInstalled) return first;
          window.__wakePhoneHideInstalled = true;
          // 公式側がボタンを作り直したら、その場で隠し直す。監視の通知は
          // 描画の前（マイクロタスク）に来るので、遅らせずにそのまま走らせると
          // ちらつかない。隠れた後の通知は「印がある」で即座に返るので、
          // チャットの描き替えのたびに採点を回す形にはならない。
          // 見つからなかった直後だけは例外で、300ms以内の再走査を1回に
          // まとめる。捨てずに遅らせて走らせるので、その間に電話が
          // 現れても1秒の受け皿を待たずに隠れる。C# から明示で頼まれた
          // 回（installPhoneHide の最初）は今までどおりその場で探す
          const onMutate = () => {
            const miss = window.__wakePhoneMissAt || 0;
            const wait = 300 - (Date.now() - miss);
            if (!miss || wait <= 0) { hidePhoneOnce(); return; }
            if (window.__wakePhoneRetry) return;
            window.__wakePhoneRetry = setTimeout(() => {
              window.__wakePhoneRetry = null; hidePhoneOnce(); }, wait);
            if (window.__wakePhoneRetry && typeof window.__wakePhoneRetry.unref === 'function')
              window.__wakePhoneRetry.unref();
          };
          try {
            if (typeof MutationObserver !== 'undefined') {
              const target = document.documentElement || document.body;
              if (target) new MutationObserver(onMutate).observe(target,
                { childList: true, subtree: true,
                  attributes: true, attributeFilter: ['aria-label', 'title'] });
            }
          } catch (_) { }
          // CSSが当たって初めて箱が決まる回や、監視の届かない変わり方の受け皿。
          // 印があれば1回の問い合わせで終わるので、通話中ずっと回して構わない
          try {
            const t = setInterval(() => hidePhoneOnce(), 1000);
            if (t && typeof t.unref === 'function') t.unref();
          } catch (_) { }
          return first;
        }

        function scoreCard(el) {
          const r = rect(el), w = r.width * Z, h = r.height * Z;
          if (w < DIM.cardMinWidth || w > DIM.cardMaxWidth || h < DIM.cardMinHeight
              || h > DIM.cardMaxHeight || h < w * DIM.cardMinAspect) return -1e9;
          const btns = [...el.querySelectorAll(SEL.buttons)].filter(vis);
          if (btns.length < DIM.cardMinButtons || btns.length > DIM.cardMaxButtons) return -1e9;
          const video = el.querySelector('video'), canvas = el.querySelector('canvas');
          const imgs = [...el.querySelectorAll('img')].filter(vis);
          if (!video && !canvas && !imgs.length) return -1e9;
          let v = 0;
          if (video) v += W.cardVideo;
          if (canvas) v += W.cardCanvas;
          if (imgs.some(i => rect(i).height * Z > 100)) v += W.cardLargeImage;
          if (btns.length === 3) v += W.cardThreeButtons;
          for (const b of btns) { const l = label(b);
            if (RE.end.test(l)) v += W.cardEndLabel;
            if (RE.mute.test(l)) v += W.cardMuteLabel;
            if (RE.speaker.test(l)) v += W.cardSpeakerLabel; }
          let n = el, floating = false;
          for (let i = 0; i < 4 && n; i++) { const p = getComputedStyle(n).position;
            if (p === 'fixed' || p === 'absolute') floating = true; n = n.parentElement; }
          if (floating) v += W.cardFloating;
          v -= Math.abs(w - DIM.cardWidth) * 1.2 + Math.abs(h - DIM.cardHeight) * 0.6;
          if (shortText(el).length > 60) v += W.cardLongText;
          if (el.querySelector(SEL.composer)) v += W.cardComposer;
          return v;
        }
        function pickCard() {
          const marked = document.querySelector('[data-wake-card]');
          if (marked && window.__wakePlaceholder && !window.__wakePlaceholder.isConnected) {
            marked.remove(); window.__wakePlaceholder = null; return null; }
          if (marked && document.contains(marked) && rect(marked).width > 10
              && marked.querySelector('video, canvas, img'))
            return { el: marked, score: 9999, marked: true };
          let best = null, bestV = TH.cardMinScore; const seen = [];
          for (const el of document.querySelectorAll(SEL.cardCandidates)) {
            if (!vis(el) || isOurs(el)) continue;
            const v = scoreCard(el);
            if (v > 0) seen.push({ el, v });
            if (v > bestV) { bestV = v; best = el; } }
          if (best) for (const s of seen)
            if (s.el !== best && best.contains(s.el) && s.v > bestV - 250) { best = s.el; bestV = s.v; }
          return best ? { el: best, score: Math.round(bestV) } : null;
        }

        // 公式ボタンは見えなくてもDOMに残す。隠す前に印を付けるのが本道で、
        // 印が無い回（作り直しで新しい節に差し替わった等）でも、自分で隠した
        // 要素は候補に残す。vis() だけで絞ると、隠した瞬間に通話を切れなくなる。
        const buttonCandidates = card =>
          [...card.querySelectorAll(SEL.buttons)].filter(b => vis(b) || hiddenByUs(b));
        function pickEnd(card) {
          const marked = card.querySelector('[data-wake-end]');
          if (marked) return marked;
          let best = null, bestV = TH.endMinScore;
          const cands = buttonCandidates(card);
          cands.forEach((b, i) => {
            const l = label(b), r = rect(b); let v = 0;
            if (RE.end.test(l)) v += W.endLabel;
            if (RE.mute.test(l) || RE.speaker.test(l)) v += W.endMuteOrSpeaker;
            if (isRed(b)) v += W.endRed;
            const svg = b.querySelector('svg');
            if (svg && phoneSvgRe.test([...svg.querySelectorAll('path')].map(x => x.getAttribute('d')||'').join(' ')))
              v += W.endSvgSignature;
            // 隠れていると箱が0になるので、その回はDOMの並びを右寄りの代わりにする
            v += r.width > 0 ? (r.left / Math.max(1, innerWidth)) * 100
              : (cands.length > 1 ? i / (cands.length - 1) * 100 : 0);
            if (v > bestV) { bestV = v; best = b; } });
          return best;
        }
        // 記録だけ。候補の条件も点数も pickEnd も変えない
        function endSearchDiag(card) {
          if (!card) return '';
          const marked = card.querySelector('[data-wake-end]');
          const cands = buttonCandidates(card);
          let best = null, bestV = Number.NEGATIVE_INFINITY, bestL = '-', bestParts = '-';
          cands.forEach((b, i) => {
            const l = label(b), r = rect(b); let v = 0; const parts = [];
            if (RE.end.test(l)) { v += W.endLabel; parts.push('label:' + W.endLabel); }
            if (RE.mute.test(l) || RE.speaker.test(l)) { v += W.endMuteOrSpeaker; parts.push('mute:' + W.endMuteOrSpeaker); }
            if (isRed(b)) { v += W.endRed; parts.push('red:' + W.endRed); }
            const svg = b.querySelector('svg');
            if (svg && phoneSvgRe.test([...svg.querySelectorAll('path')].map(x => x.getAttribute('d')||'').join(' ')))
              { v += W.endSvgSignature; parts.push('sig:' + W.endSvgSignature); }
            const right = r.width > 0 ? (r.left / Math.max(1, innerWidth)) * 100
              : (cands.length > 1 ? i / (cands.length - 1) * 100 : 0);
            v += right; parts.push('right:' + Math.round(right));
            if (v > bestV) { bestV = v; best = b; bestL = (l || '-').slice(0, 40) || '-';
              bestParts = parts.join(',') || '-'; } });
          const min = TH.endMinScore;
          const why = marked ? 'matched' : cands.length === 0 ? 'no-cands'
            : best && bestV > min ? 'matched' : 'below-min';
          const score = cands.length ? Math.round(bestV) : '-';
          return `n=${cands.length} best=${score} label=${bestL} why=${why} min=${min}`
            + ` parts=${bestParts} marked=${marked ? 1 : 0}`;
        }
        function pickMute(card, end) {
          const marked = card.querySelector('[data-wake-mute]');
          if (marked) return marked;
          let best = null, bestV = TH.muteMinScore;
          const cands = buttonCandidates(card);
          // 終了とスピーカーを除いて1つだけ残るなら、それがマイクでまず間違いない。
          // 2つ残る回は並びだけでは決めない（スピーカーや終了を押すより、押さない）
          const rest = cands.filter(b => b !== end && !RE.speaker.test(label(b)));
          cands.forEach((b, i) => {
            if (b === end) return;
            const l = label(b); let v = 0;
            if (RE.mute.test(l)) v += W.muteLabel;
            if (RE.end.test(l) || RE.speaker.test(l)) v += W.muteEndOrSpeaker;
            if (isRed(b)) v += W.muteRed;
            if (cands.length === 3 && i === 1) v += W.muteMiddle;
            if (end && rest.length === 1 && rest[0] === b) v += W.muteOnlyRemaining;
            if (v > bestV) { bestV = v; best = b; } });
          return best;
        }
        function markButtons(card) {
          const end = pickEnd(card);
          if (end) end.setAttribute('data-wake-end', '1');
          const mute = pickMute(card, end);
          if (mute) mute.setAttribute('data-wake-mute', '1');
          return { end, mute };
        }

        // ミュート状態。公式の表示から読める回はそれを正とする。
        // 「ミュートを解除」「Unmute」は今ミュート中という意味なので先に見る。
        // aria-pressed は、ラベルがミュート側なら押下＝ミュート中、ラベルが
        // マイクそのものなら押下＝マイクが入っている、と読む。どちらでもない
        // ラベル（「マイク」だけ等）は分からないので null のままにし、こちらで
        // 押した回数で数える。
        function readMuteDom(btn) {
          if (!btn) return null;
          const text = (label(btn) + ' ' + shortText(btn)).trim();
          if (RE.unmuteAction.test(text)) return { v: true, src: 'label' };
          const p = btn.getAttribute('aria-pressed');
          if (p === 'true' || p === 'false') {
            const pressed = p === 'true';
            if (RE.muteAction.test(text)) return { v: pressed, src: 'pressed' };
            if (RE.mute.test(text)) return { v: !pressed, src: 'mic-pressed' };
          }
          if (RE.muteAction.test(text)) return { v: false, src: 'label' };
          return null;
        }
        function muteState(card) {
          const st = callState(card);
          // 印は付けない。後始末の直後に呼ばれても印を残さないため
          const btn = card.querySelector('[data-wake-mute]') || pickMute(card, pickEnd(card));
          const dom = readMuteDom(btn);
          if (dom) { st.muted = dom.v; st.muteSource = dom.src; }
          return st;
        }

        const isVideoPlaying = el => el.tagName === 'VIDEO' && !el.paused && !el.ended
          && el.readyState >= 2 && el.videoWidth > 0;
        // カードの中のアバター（video / canvas / 大きな img）を特定する。
        // 小さなアイコン画像と、横に平たい波形キャンバスのようなものは門で落とす。
        // 残りはまず「動いている見込み」の段で分け（再生中のvideo > canvas >
        // 止まった/未準備のvideo > img）、同じ段の中だけ採点で並べる。採点だけだと
        // 面積とラベルで大きな静止画が再生中のvideoに勝つ余地があった。
        // ぼかした背景の写しは動いていても本物ではないので最下段に置く。
        function scoreAvatar(el, cr) {
          const tag = el.tagName.toLowerCase(), r = rect(el);
          const base = { el, tag, w: r.width, h: r.height, score: -1e9, gate: '', rank: 0, dimmed: false };
          if (!vis(el)) return { ...base, gate: 'hidden' };
          const area = (r.width * r.height) / Math.max(1, cr.width * cr.height);
          if (r.width * Z < DIM.avatarMinDip || r.height * Z < DIM.avatarMinDip)
            return { ...base, gate: 'small' };
          if (area < DIM.avatarMinAreaRatio) return { ...base, gate: 'area' };
          if (r.height / Math.max(1, cr.height) < DIM.avatarMinHeightRatio)
            return { ...base, gate: 'flat' };
          let v = tag === 'video' ? W.avatarVideo : tag === 'canvas' ? W.avatarCanvas : W.avatarImage;
          v += Math.min(1, area) * W.avatarAreaRatio;
          const words = [label(el), el.getAttribute('class')||'', el.getAttribute('alt')||'',
            el.getAttribute('src')||''].join(' ');
          if (RE.avatar.test(words)) v += W.avatarLabel;
          const ready = tag === 'video' ? (el.readyState >= 2 && el.videoWidth > 0)
            : tag === 'img' ? (el.complete && el.naturalWidth > 0) : (el.width > 0 && el.height > 0);
          if (ready) v += W.avatarReady;
          // ぼかした背景の写しや薄い飾りは本物より前に来させない
          const s = getComputedStyle(el);
          const dimmed = Number(s.opacity) < 0.5 || /blur\(/.test(s.filter || '');
          if (dimmed) v += W.avatarDimmed;
          const dx = ((r.left + r.width / 2) - (cr.left + cr.width / 2)) / Math.max(1, cr.width);
          const dy = ((r.top + r.height / 2) - (cr.top + cr.height / 2)) / Math.max(1, cr.height);
          v += Math.min(1, Math.sqrt(dx * dx + dy * dy) * 2) * W.avatarOffCenter;
          const rank = dimmed ? 0
            : tag === 'video' ? (ready && !el.paused && !el.ended ? 4 : 2)
            : tag === 'canvas' ? (ready ? 3 : 1) : 1;
          return { ...base, score: v, rank, dimmed };
        }
        function pickAvatar(card) {
          const cr = rect(card);
          const cands = [...card.querySelectorAll(SEL.avatarCandidates)]
            .filter(el => !isOurs(el)).map(el => scoreAvatar(el, cr));
          const scored = cands.filter(c => !c.gate)
            .sort((a, b) => b.rank - a.rank || b.score - a.score);
          // 段が上でも足切り未満の候補で全体を落とさない（弱いcanvasの陰に
          // 確かなimgがいる回は img を出す）
          const pick = scored.find(c => c.score >= TH.avatarMinScore) || null;
          // 落ちた回も、一番惜しかった候補をログに残す。実機の1行で足切りや
          // 門のどこを緩めるか決められるように。候補の全容（cands）も返す。
          // 「別の要素が動いていた」は、選ばなかった側を測り続けて初めて割れる
          const best = pick || scored[0]
            || [...cands].sort((a, b) => b.w * b.h - a.w * a.h)[0] || null;
          return { pick, best, cands };
        }
        const bestDiag = b => !b ? 'none'
          : `${b.tag} ${b.gate ? 'gate=' + b.gate : 'score=' + rnd(b.score)} box=${rnd(b.w)}x${rnd(b.h)}`;

        // アバターの映像そのものに黒い背景が焼き込まれているか、四隅を標本して見る。
        // 黒いと分かった回だけカードに mix-blend-mode: screen を掛けて、黒を自前の
        // 炭色とオーラへ溶かす。透明な回に掛けるとキャラの色まで白っぽく洗われる
        // ので掛けない。標本が取れない回（CORSで汚染、まだ描けていない）は通常表示
        // のままにし、apply のたびに1回だけ試し直す。24x24の縮小なので軽い。
        // 要素の今の絵を小さく写して読む。黒背景の標本と動きの測定で共用する。
        // 読めるのは要素の中身で、合成後の画面ではない。ここで動いていて
        // 目には静止して見えるなら、疑いは合成（mix-blend 等）や WebView の
        // 提示側へ移る。そこまで含めて1行で切り分けられる形にしておく
        function readPixels(el, size) {
          const tag = el.tagName.toLowerCase();
          if (tag === 'video' && !(el.readyState >= 2 && el.videoWidth > 0)) return { kind: 'not-ready' };
          if (tag === 'img' && !(el.complete && el.naturalWidth > 0)) return { kind: 'not-ready' };
          if (tag === 'canvas' && !(el.width > 0 && el.height > 0)) return { kind: 'not-ready' };
          try {
            const c = document.createElement('canvas'); c.width = size; c.height = size;
            const x = c.getContext('2d', { willReadFrequently: true });
            if (!x) return { kind: 'error' };
            x.drawImage(el, 0, 0, size, size);
            try { return { kind: 'ok', data: x.getImageData(0, 0, size, size).data }; }
            catch (_) { return { kind: 'tainted' }; }
          } catch (_) { return { kind: 'error' }; }
        }
        function sampleAvatar(el) {
          const p = readPixels(el, 24);
          if (p.kind !== 'ok') return { kind: p.kind, diag: p.kind };
          const d = p.data;
          // 四隅から少し内側。角丸で四隅だけ透明な絵でも、中の黒を拾える位置
          const px = [[2,2],[21,2],[2,21],[21,21]].map(([x, y]) => {
            const i = (y * 24 + x) * 4;
            return { lum: Math.round(0.2126 * d[i] + 0.7152 * d[i+1] + 0.0722 * d[i+2]), a: d[i+3] }; });
          const opaque = px.filter(p => p.a >= 16);
          const lums = px.map(p => p.a >= 16 ? p.lum : 'a' + p.a).join(',');
          if (!opaque.length) return { kind: 'transparent', diag: `transparent(${lums})` };
          // 映像が始まった直後の真っ黒なコマを黒い背景と決めてしまわない。
          // キャラが出ていなければ画面のどこも明るくないので、次の apply で見直す
          let brightest = 0;
          for (let i = 0; i < d.length; i += 4)
            if (d[i+3] >= 16) brightest = Math.max(brightest,
              0.2126 * d[i] + 0.7152 * d[i+1] + 0.0722 * d[i+2]);
          if (brightest <= TH.avatarDarkMaxLuminance)
            return { kind: 'blank', diag: `blank(${lums})` };
          const dark = opaque.filter(p => p.lum <= TH.avatarDarkMaxLuminance);
          // 動いている腕が隅に1つ入っても黒い背景は黒い。3隅、または明るい隅が
          // 無いまま2隅が黒ければ黒とみなす
          if (dark.length >= 3 || (dark.length >= 2 && dark.length === opaque.length))
            return { kind: 'dark', diag: `dark(${lums})` };
          return { kind: 'light', diag: `light(${lums})` };
        }

        // ── 動きの測定 ──
        // 既存の apply（350/700ms）に乗せて、3秒の窓ごとに
        //   video: currentTime の進み、提示フレーム数、画素の変化
        //   canvas: 画素の変化
        // を測る。判定は
        //   moving          絵そのものが変わっている
        //   playing-static  再生は進むのに絵が変わらない（公式側が静止画を送る形）
        //   paused/stalled  再生位置が進んでいない（こちらが止めた疑いを含む）
        //   static          canvas の絵が変わらない
        // のどれかで、診断の文字列は判定が変わったときだけ書き換える。
        // currentTime を生で出すと診断が毎回変わり、C# 側の「変わったときだけ
        // ログ」が700msごとの連投になるため、数字は判定した窓のもので留める。
        const MOTION_WINDOW_MS = 3000;
        // 32x32 のうち、圧縮ノイズでは説明のつかない大きさで変わった画素の数。
        // 瞬きだけでも数画素は大きく変わるので、足切りは3画素と低く置く
        function pixDiff(a, b) {
          let changed = 0;
          for (let i = 0; i < a.length; i += 4)
            if (Math.abs(a[i] - b[i]) > 16 || Math.abs(a[i+1] - b[i+1]) > 16
                || Math.abs(a[i+2] - b[i+2]) > 16 || Math.abs(a[i+3] - b[i+3]) > 16) changed++;
          return changed;
        }
        // 提示フレームの数え上げ。currentTime が進んでいてもフレームが
        // 提示されていない回（画面外・遮蔽で描画が止まる形）と分けるため
        function armFrames(el) {
          if (el.tagName !== 'VIDEO' || el.__wakeRvfc
              || typeof el.requestVideoFrameCallback !== 'function') return;
          el.__wakeRvfc = true; el.__wakeFrames = el.__wakeFrames || 0;
          const cb = () => { el.__wakeFrames++;
            try { el.requestVideoFrameCallback(cb); } catch (_) { el.__wakeRvfc = false; } };
          try { el.requestVideoFrameCallback(cb); } catch (_) { el.__wakeRvfc = false; }
        }
        // 供給元の種類だけ残す。URLそのものはログに出さない
        function videoSource(el) {
          if (el.srcObject) return 'stream';
          const s = el.currentSrc || el.getAttribute('src') || '';
          return !s ? 'none' : s.startsWith('blob:') ? 'blob' : 'file';
        }
        function videoTrack(el) {
          try {
            const st = el.srcObject;
            const t = st && st.getVideoTracks ? st.getVideoTracks()[0] : null;
            if (!t) return 'none';
            return (t.readyState || '?') + (t.muted ? '/muted' : '')
              + (t.enabled === false ? '/disabled' : '');
          } catch (_) { return '?'; }
        }
        function motionInfo(st, el) {
          const doc = 'doc=' + (document.visibilityState || '?');
          const play = st.playEl === el && st.playResult ? ' play=' + st.playResult : '';
          if (el.tagName !== 'VIDEO') return doc + play;
          return `rs=${el.readyState} paused=${el.paused ? 'yes' : 'no'} `
            + `vw=${el.videoWidth || 0}x${el.videoHeight || 0} src=${videoSource(el)} `
            + `track=${videoTrack(el)} ${doc}${play}`;
        }
        function startTrack(el, known) {
          armFrames(el);
          // 窓の切り替わりでは、たった今読んだ画素を次の窓の起点にする
          const p = known || (el.tagName === 'IMG' ? { kind: 'img' } : readPixels(el, 32));
          return { at: NOW, ctLast: el.currentTime || 0, ctAdvance: 0,
            frames0: el.__wakeFrames || 0,
            pix0: p.kind === 'ok' ? p.data : null, pixKind: p.kind, pixMax: 0 };
        }
        function verdict(st, el, t) {
          const secs = ((NOW - t.at) / 1000).toFixed(1);
          const pix = t.pix0 ? 'pix=' + t.pixMax : 'pix=' + t.pixKind;
          if (el.tagName !== 'VIDEO') {
            const cat = !t.pix0 ? 'nopix' : t.pixMax >= 3 ? 'moving' : 'static';
            return { cat, text: `motion=${cat} ${pix}/${secs}s ${motionInfo(st, el)}` };
          }
          const frames = typeof el.requestVideoFrameCallback === 'function'
            ? (el.__wakeFrames || 0) - t.frames0 : null;
          const advancing = t.ctAdvance >= 0.1 || frames > 0;
          const cat = el.ended ? 'ended'
            : !advancing ? (el.paused ? 'paused' : 'stalled')
            : !t.pix0 ? 'playing-nopix'
            : t.pixMax >= 3 ? 'moving' : 'playing-static';
          return { cat, text: `motion=${cat} ct=+${t.ctAdvance.toFixed(2)}/${secs}s `
            + `frames=${frames === null ? 'na' : '+' + frames} ${pix} ${motionInfo(st, el)}` };
        }
        function observe(st, el) {
          if (el.tagName === 'IMG') {
            // drawImage はアニメーションGIFでも先頭コマしか返さないので、
            // 画素では判定しない。img を掴んでいる事実そのものを残す
            if (!st.shown.has(el)) st.shown.set(el, { cat: 'img', text: 'motion=img ' + motionInfo(st, el) });
            return st.shown.get(el);
          }
          let t = st.tracks.get(el);
          if (!t) {
            t = startTrack(el); st.tracks.set(el, t);
            if (!st.shown.has(el)) {
              const ct = el.tagName === 'VIDEO' ? ` ct=${(el.currentTime || 0).toFixed(2)}` : '';
              st.shown.set(el, { cat: 'probing', text: `motion=probing${ct} ` + motionInfo(st, el) });
            }
            return st.shown.get(el);
          }
          if (el.tagName === 'VIDEO') {
            const ct = el.currentTime || 0;
            // ループ再生で先頭へ戻った回も「進んだ」として数える
            t.ctAdvance += ct >= t.ctLast ? ct - t.ctLast : ct;
            t.ctLast = ct;
          }
          const p = readPixels(el, 32);
          if (p.kind === 'ok') {
            if (!t.pix0) { t.pix0 = p.data; t.pixKind = 'ok'; }
            else t.pixMax = Math.max(t.pixMax, pixDiff(t.pix0, p.data));
          } else if (!t.pix0) t.pixKind = p.kind;
          if (NOW - t.at < MOTION_WINDOW_MS) return st.shown.get(el);
          const v = verdict(st, el, t);
          if (st.shown.get(el)?.cat !== v.cat) st.shown.set(el, v);
          st.verdictAt.set(el, NOW);
          st.tracks.set(el, startTrack(el, p));   // 次の窓。途中で止まっても遷移で残る
          return st.shown.get(el);
        }
        // 選んだ要素と、門を通った他の video/canvas を測る。掴んだ側が
        // 止まっていて別の要素の絵が変わっていたら、次の apply で乗り換える
        // （波形のような平たい canvas とぼかした背景は乗り換え先にしない）。
        // 隠した canvas の裏地は display:none でも読めるが、公式側が描画
        // 自体を止めていれば moving にはならない。others の一覧は残るので、
        // その回も「何が同居していたか」はログで分かる
        const MOTION_QUIET_MS = 15000;
        function updateMotion(st, avatar) {
          // 掴んだ要素が動いていると確定したら、画素の読み戻しを
          // しばらく休む。drawImage からの読み戻しはGPUと同期する分が
          // 高く、通話の間700msごとにアバターと同居要素の分だけ
          // 払い続けていた。止めきりにはしない。間隔が空いたら窓を
          // 捨てて新しい3秒で測り直すので、途中で止まればその遷移は
          // 今までどおり診断に残るし、別の要素への乗り換えも効く。
          // 古い窓のまま読むと、止まる前の変化まで含んで「動いている」
          // になってしまうため、測り直しは必ず新しい窓からだ
          const shown = st.shown.get(avatar);
          if (shown?.cat === 'moving' && st.verdictAt.has(avatar)) {
            if (NOW - st.verdictAt.get(avatar) < MOTION_QUIET_MS) return shown;
            st.tracks.clear(); st.verdictAt.clear();
          }
          const main = observe(st, avatar);
          let otherMoving = null;
          for (const c of st.inventory) {
            if (c.el === avatar || c.gate || c.tag === 'img') continue;
            const s = observe(st, c.el);
            if (s.cat === 'moving' && !c.dimmed && !otherMoving) otherMoving = c.el;
          }
          if (otherMoving && ['paused','stalled','ended','playing-static','static','img'].includes(main.cat))
            st.pending = otherMoving;
          return main;
        }
        function othersDiag(st, avatar) {
          const others = st.inventory.filter(c => c.el !== avatar);
          if (!others.length) return 'others=none';
          const sorted = [...others].sort((a, b) =>
            (a.tag === 'img') - (b.tag === 'img') || b.w * b.h - a.w * a.h);
          const parts = sorted.slice(0, 3).map(c =>
            `${c.tag}:${rnd(c.w)}x${rnd(c.h)}/${c.gate || st.shown.get(c.el)?.cat || 'ok'}`);
          return 'others=' + parts.join(',') + (sorted.length > 3 ? '+' + (sorted.length - 3) : '');
        }
        // 止まっている video の再生を試みる。消音はしない（通話の音がこの
        // 要素から出ている作りがあり得る）。自動再生制限で弾かれたら名前だけ
        // 診断に残して諦め、公式側が意図して止めている回と喧嘩しないよう
        // 3秒間隔・5回までに絞る。再生が確認できたら回数は戻す
        function tryPlay(st, el, force) {
          if (!el || el.tagName !== 'VIDEO' || !el.paused || el.ended
              || typeof el.play !== 'function') return;
          if (st.playEl !== el) { st.playEl = el; st.playTries = 0; st.playAt = -1e9; st.playResult = ''; }
          if (!force && (NOW - st.playAt < 3000 || st.playTries >= 5)) return;
          st.playAt = NOW; st.playTries++;
          try {
            const p = el.play();
            if (p && typeof p.then === 'function') {
              st.playResult = 'pending';
              p.then(() => { st.playResult = 'ok'; },
                e => { st.playResult = 'rejected:' + ((e && e.name) || 'error'); });
            } else st.playResult = 'ok';
          } catch (e) { st.playResult = 'rejected:' + ((e && e.name) || 'error'); }
        }

        const clearMarks = (root, attrs) => {
          for (const a of attrs) for (const el of root.querySelectorAll('[' + a + ']')) el.removeAttribute(a); };
        // アバターとその祖先だけを残し、他は全部隠す。アバター自体はDOMで動かさない
        // （アバターだけ抜き出すことはしない。カードごとの移動も video の祖先の
        // 再親付けに変わりはないので、そちらは prepareCard で前後を測って戻す）。
        // 毎回の apply で同じ結果になるように、違う印だけを書き換える。
        function markAvatarTree(card, avatar) {
          const keep = new Set(), hide = new Set();
          let n = avatar.parentElement;
          while (n && n !== card) { keep.add(n); n = n.parentElement; }
          (function walk(el) {
            for (const ch of [...el.children]) {
              if (ch === avatar) continue;
              if (keep.has(ch)) walk(ch); else hide.add(ch);
            }
          })(card);
          (function all(el) {
            for (const ch of [...el.children]) {
              const want = ch === avatar ? 'data-wake-avatar'
                : keep.has(ch) ? 'data-wake-keep' : hide.has(ch) ? 'data-wake-hidden' : '';
              for (const a of ['data-wake-avatar','data-wake-keep','data-wake-hidden']) {
                if (a === want) { if (!ch.hasAttribute(a)) ch.setAttribute(a, '1'); }
                else if (ch.hasAttribute(a)) ch.removeAttribute(a);
              }
              all(ch);
            }
          })(card);
        }

        function clearOurs() {
          document.getElementById('wake-backdrop')?.remove();
          document.getElementById('wake-style')?.remove();
          // カードの外に印が残っていても全部戻す。次の通話に前回の印を持ち込まない
          for (const el of document.querySelectorAll(
              '[data-wake-avatar],[data-wake-keep],[data-wake-hidden],[data-wake-end],[data-wake-mute]'))
            for (const a of ['data-wake-avatar','data-wake-keep','data-wake-hidden','data-wake-end','data-wake-mute'])
              el.removeAttribute(a);
          for (const el of document.querySelectorAll('[data-wake-card]')) {
            el.removeAttribute('data-wake-card');
            delete el.dataset.wakeW; delete el.dataset.wakeH;
            const ph = window.__wakePlaceholder;
            if (ph && ph.parentNode) { ph.parentNode.insertBefore(el, ph); ph.remove(); }
            window.__wakePlaceholder = null; }
          if (window.__wakePlaceholder) { window.__wakePlaceholder.remove(); window.__wakePlaceholder = null; }
          window.__wakeCall = null;
        }
        function prepareCard(card) {
          let b = document.getElementById('wake-backdrop');
          if (!b) { b = document.createElement('div'); b.id = 'wake-backdrop'; document.body.appendChild(b);
            // 背後を不透明な面で覆うだけ。チャットのDOMに触らないので通話が切れる経路が無い。
            // カードの周りの空気（Aura の発光）はここでしか描けない。
            // WebView2 は HWND で常に最前面なので、WPF 側にぼかしを置いても
            // その上に WebView が乗って見えない。モックにあった同心円2本は
            // アバターに円が掛かって見えるので外した（2026-12-22 作者）。
            // 菫と青緑の発光だけが残る。
            const bg = getComputedStyle(document.body).backgroundColor;
            b.style.cssText = 'position:fixed;inset:0;z-index:2147482000;background:'
              + (/rgba\(\s*0\s*,\s*0\s*,\s*0\s*,\s*0\s*\)/.test(bg) ? '#181819' : bg) + ';'; }
          const st = callState(card);
          if (card.parentElement !== document.body) {
            // こちらが再生を止めうる一番の経路。カードの再親付けは中の video を
            // 一度ドキュメントから外すので、ブラウザが再生を止める作りがあり得る。
            // 移動前に再生していた video を覚え、止まっていたらその場で戻す。
            // 診断の move= に前後が残るので、犯人だったかどうかも次回で割れる
            const videos = [...card.querySelectorAll('video')];
            const playing = videos.filter(v => !v.paused && !v.ended);
            const ph = document.createComment('wake-card');
            card.parentNode?.insertBefore(ph, card);
            window.__wakePlaceholder = ph;
            document.body.appendChild(card);
            const stopped = playing.filter(v => v.paused);
            st.move = !videos.length ? 'no-video' : stopped.length ? 'paused-it'
              : playing.length ? 'kept' : 'was-paused';
            for (const v of stopped) tryPlay(st, v, true);
          }
          card.setAttribute('data-wake-card', '1');
          if (!card.dataset.wakeW) { const r = rect(card);
            card.dataset.wakeW = String(r.width); card.dataset.wakeH = String(r.height); }
          return st;
        }
        function setStyle(css) {
          let s = document.getElementById('wake-style');
          if (!s) { s = document.createElement('style'); s.id = 'wake-style'; document.head.appendChild(s); }
          if (s.textContent !== css) s.textContent = css;
        }
        // 受け皿のカード表示。今までの形そのままで、理由は診断に残す
        function showCard(card, st, why) {
          const w = parseFloat(card.dataset.wakeW), h = parseFloat(card.dataset.wakeH);
          // 窓の大きさは変えず、カードを窓に収まる範囲で丸ごと拡げる。点滅はさせない。
          const scale = Math.max(0.5, Math.min((innerWidth - dip(48)) / w, (innerHeight - dip(48)) / h));
          setStyle('[data-wake-card]{position:fixed !important;left:50% !important;top:50% !important;'
            + 'right:auto !important;bottom:auto !important;margin:0 !important;'
            + `width:${w}px !important;height:${h}px !important;`
            + `transform:translate(-50%,-50%) scale(${scale}) !important;`
            + 'transform-origin:center center !important;z-index:2147483000 !important;'
            + 'box-shadow:0 0 0 2px rgba(124,108,255,.85),0 0 70px rgba(124,108,255,.35),'
            + '0 18px 60px rgba(0,0,0,.65) !important;}');
          st.mode = 'card';
          st.diag = `mode=card scale=${scale.toFixed(2)} ${why} move=${st.move} ${st.buttons}`;
        }
        function showAvatar(card, avatar, st) {
          const aw = st.avatarW, ah = st.avatarH;
          // transform scale ではなく要素そのものの寸法を変える。切り抜きもしない
          // （160x274の一部を拡大するとぼやけ、アバターが動くたびに縁が欠ける）。
          // 元の箱の縦横比を保ち、object-fit には触らないので、公式の切り取り方
          // のまま大きくなる。映像は生きた要素のままで、静止画に置き換えない。
          const k = Math.min(Math.max(40, innerWidth - dip(48)) / aw,
            Math.max(40, innerHeight - dip(48)) / ah);
          const tw = Math.round(aw * k * 10) / 10, th = Math.round(ah * k * 10) / 10;
          if (!st.screen) {
            const s = sampleAvatar(avatar);
            st.sample = s.diag;
            // 黒と分かったらそこで留めて標本も止める（腕が隅に入った次の標本で
            // 戻さないため）。だから診断の sample=dark(0,0,0,0) が通話中ずっと
            // 同じなのは仕様で、絵が止まっている証拠ではない。dark の判定には
            // 画面のどこかが明るいことが要るので、実フレームは1回読めている。
            // 動きの証拠は motion= の方を見る
            if (s.kind === 'dark') st.screen = true;
          }
          const strip = 'margin:0 !important;padding:0 !important;border:0 !important;'
            + 'outline:0 !important;box-shadow:none !important;border-radius:0 !important;'
            + 'background:transparent !important;background-image:none !important;'
            + 'overflow:visible !important;min-width:0 !important;min-height:0 !important;'
            + 'max-width:none !important;max-height:none !important;aspect-ratio:auto !important;'
            + 'opacity:1 !important;visibility:visible !important;'
            // 公式側の省電力（描画の間引き）をアバターと祖先では効かせない
            + 'content-visibility:visible !important;contain:none !important;'
            // 祖先に直接書かれた名前などの文字節は display:none で消えない
            + 'color:transparent !important;font-size:0 !important;line-height:0 !important;'
            + 'text-shadow:none !important;transition:none !important;';
          setStyle(
            `[data-wake-card]{position:fixed !important;left:50% !important;top:50% !important;`
            + 'right:auto !important;bottom:auto !important;display:block !important;'
            + `width:${tw}px !important;height:${th}px !important;${strip}`
            + 'transform:translate(-50%,-50%) !important;transform-origin:center center !important;'
            + 'z-index:2147483000 !important;pointer-events:none !important;'
            // カードがスタッキング文脈を作るので、子ではなくカード自体に掛ける。
            // 子に掛けてもカードの中の透明と混ざるだけで、背後のオーラへ溶けない
            + (st.screen ? 'mix-blend-mode:screen !important;' : '') + '}'
            + '[data-wake-keep]{position:static !important;display:block !important;'
            + 'width:100% !important;height:100% !important;inset:auto !important;float:none !important;'
            + `transform:none !important;flex:none !important;${strip}}`
            + '[data-wake-avatar]{position:static !important;display:block !important;'
            + `width:${tw}px !important;height:${th}px !important;inset:auto !important;float:none !important;`
            + `transform:none !important;flex:none !important;vertical-align:top !important;${strip}}`
            + '[data-wake-hidden]{display:none !important;}'
            // 濃淡の覆いや縁が疑似要素で描かれている作りにも効かせる
            + '[data-wake-card]::before,[data-wake-card]::after,[data-wake-keep]::before,'
            + '[data-wake-keep]::after,[data-wake-avatar]::before,[data-wake-avatar]::after'
            + '{display:none !important;content:none !important;}'
            + '[data-wake-avatar]::-webkit-media-controls{display:none !important;}');
          st.mode = 'avatar';
          st.diag = `mode=avatar avatar=${avatar.tagName.toLowerCase()} score=${st.avatarScore} `
            + `box=${rnd(aw)}x${rnd(ah)}>${rnd(tw)}x${rnd(th)} screen=${st.screen ? 'yes' : 'no'} `
            + `sample=${st.sample} move=${st.move} ${st.motion ? st.motion.text : 'motion=-'} `
            + `${othersDiag(st, avatar)}${st.switchNote ? ' ' + st.switchNote : ''} ${st.buttons}`;
        }
        // 選び直すかどうか。監視は既存の apply の周期だけで、見るのは要素の
        // 同一性と再生状態の安い確認に限る。隠した枝の中に後から入った
        // video/canvas は箱が0でも同一性では拾える
        function shouldRepick(card, avatar, st) {
          if (st.pending && st.pending !== avatar && card.contains(st.pending)) return true;
          if (!st.known) return true;
          const media = [...card.querySelectorAll(SEL.avatarCandidates)].filter(el => !isOurs(el));
          if (media.some(el => !st.known.has(el) && el.tagName !== 'IMG')) return true;
          // 掴んでいる側が再生中のvideoでないのに、別のvideoが再生を始めた
          if (!isVideoPlaying(avatar) && media.some(el => el !== avatar && isVideoPlaying(el))) return true;
          // 静止画を掴んでいる間は3秒ごとに見直す。canvas が現れる・拡がる・
          // 透けるのをやめる、といった変化は同一性だけでは拾えない
          if (avatar.tagName === 'IMG' && NOW - st.lastPickAt >= 3000) return true;
          return false;
        }
        function showCall(card, forceCard) {
          const st = prepareCard(card);
          if (forceCard) {
            // 覆いの猶予を過ぎた回。窓側がカード表示で確定させてから
            // 覆いを外すので、アバターの印が半端に残った姿は見せない。
            // 印を全部外して公式の操作系を戻し、ボタンだけ拾い直す
            document.getElementById('wake-style')?.remove();
            clearMarks(card, ['data-wake-avatar','data-wake-keep','data-wake-hidden']);
            const btns = markButtons(card);
            st.buttons = `end=${btns.end ? 'ok' : 'none'} muteBtn=${btns.mute ? 'ok' : 'none'}`;
            showCard(card, st, 'cover-timeout');
            return st;
          }
          let avatar = card.querySelector('[data-wake-avatar]');
          if (avatar && !(st.avatarW > 0)) avatar = null;
          let btns;
          if (!avatar || shouldRepick(card, avatar, st)) {
            // 測る前に自分のCSSと印を外す。前回カード表示だった回は transform で
            // 拡がった箱しか読めず、元の寸法が分からなくなる。同じJSの中で付け直す
            // ので、途中の姿が描かれることはない。アバターが遅れて現れる回も、
            // 次の apply でここへ来て見つかる
            document.getElementById('wake-style')?.remove();
            clearMarks(card, ['data-wake-avatar','data-wake-keep','data-wake-hidden']);
            btns = markButtons(card);
            const found = pickAvatar(card);
            st.inventory = found.cands;
            st.known = new Set(found.cands.map(c => c.el));
            st.lastPickAt = NOW;
            let pick = found.pick;
            const cur = avatar ? found.cands.find(c => c.el === avatar && !c.gate) : null;
            const pending = st.pending ? found.cands.find(c => c.el === st.pending && !c.gate) : null;
            st.pending = null;
            // 動きの実測で決まった乗り換えが最優先。そうでなければ、今の要素より
            // 段が上の候補が現れたときだけ替える（同じ段の採点差で往復しない）
            if (pending && pending.el !== avatar) pick = pending;
            else if (cur && pick && pick.el !== avatar && pick.rank <= cur.rank) pick = cur;
            if (!pick) {
              st.buttons = `end=${btns.end ? 'ok' : 'none'} muteBtn=${btns.mute ? 'ok' : 'none'}`;
              st.avatarW = 0; st.avatarH = 0; st.screen = false; st.sample = '-'; st.motion = null;
              showCard(card, st, `avatar=none best=${bestDiag(found.best)}`);
              return st;
            }
            if (pick.el !== avatar) {
              if (avatar) st.switchNote = `switch=${avatar.tagName.toLowerCase()}>${pick.tag}`;
              avatar = pick.el;
              st.screen = false; st.sample = '-'; st.motion = null;
              // 移動直後に戻した再生の結果は、その要素のものなら持ち越す
              if (st.playEl !== avatar) { st.playEl = null; st.playResult = ''; st.playTries = 0; }
            }
            st.avatarScore = rnd(pick.score);
            st.avatarW = pick.w; st.avatarH = pick.h;
          } else {
            // 公式側がボタンを作り直していたら、新しい節はまだ隠れていないうちに拾う
            btns = markButtons(card);
          }
          st.buttons = `end=${btns.end ? 'ok' : 'none'} muteBtn=${btns.mute ? 'ok' : 'none'}`;
          let noEndAvatar = false;
          if (!btns.end) {
            // 自分で押せない操作系は隠さない、が原則だ。ただし映像が
            // 実際に流れ始めた video は、接続が立った証拠として扱い、
            // 終了ボタンの特定を待たずにアバター表示へ進む（2026-12-23
            // 作者決定。実機では特定が押下から約1.4秒遅れており、その間
            // ずっと覆いが掛かっていた）。特定の探索は裏で続き、猶予
            // （覆いの猶予と同じ3秒）を過ぎても特定できない回は公式
            // カードへ戻して固定する。本人がそのまま切れる形を失わない
            // ための受け皿で、この通話の間はアバターへは戻さない。
            // 映像が流れていない回と video でない回は、今までどおり
            // カードのまま特定を待つ
            const liveVideo = avatar.tagName === 'VIDEO' && isVideoPlaying(avatar);
            if (liveVideo && !st.noEndLocked) {
              if (st.noEndSince == null) st.noEndSince = NOW;
              if (NOW - st.noEndSince > 3000) {
                st.noEndLocked = true;
                showCard(card, st,
                  `avatar=${avatar.tagName.toLowerCase()}-held reason=no-end ${othersDiag(st, avatar)}`);
                return st;
              }
              noEndAvatar = true;
            } else {
              showCard(card, st,
                `avatar=${avatar.tagName.toLowerCase()}-held reason=no-end ${othersDiag(st, avatar)}`);
              return st;
            }
          } else {
            st.noEndSince = null;
          }
          markAvatarTree(card, avatar);
          if (avatar.tagName === 'VIDEO' && !avatar.paused) st.playTries = 0;
          tryPlay(st, avatar, false);
          st.motion = updateMotion(st, avatar);
          showAvatar(card, avatar, st);
          if (noEndAvatar) st.diag += ' no-end-avatar';
          return st;
        }

        // 今出している形と、その形になっていることの確認。窓側はこれを
        // 見て覆いを外すので、印を付けた事実では足りない。アバターが
        // 実際に見えていて、隠したはずの操作系が見えていないことまで
        // 確かめる。公式側のCSSに負けてピルが残った回や、映像の箱が
        // 潰れた回は、ここで落ちて覆いが残り、猶予の後にカード表示へ
        // 確定する。公式カードの一瞬の露出はこの確認が塞ぐ
        function presentedForm(card) {
          const st = window.__wakeCall;
          if (!card || !st || st.card !== card || !st.mode) return { form: '', ok: false };
          const style = !!document.getElementById('wake-style');
          if (st.mode === 'card') return { form: 'card', ok: style && vis(card) };
          const avatar = card.querySelector('[data-wake-avatar]');
          const r = avatar ? rect(avatar) : { width: 0, height: 0 };
          const ok = style && !!document.getElementById('wake-backdrop')
            && !!avatar && vis(avatar) && r.width >= 40 && r.height >= 40
            && [...card.querySelectorAll('[data-wake-hidden]')]
                 .every(el => getComputedStyle(el).display === 'none')
            && [...card.querySelectorAll(SEL.buttons)].every(b => !vis(b));
          return { form: 'avatar', ok };
        }
        // 空振りの回の画面の要約。媒体の数と寸法、UIのラベルまでで、
        // チャット本文も題名も入れない（title 属性は見ない）。
        // 組むのは summary の回だけなので、通話中の apply は重くならない
        function callSummary() {
          const safe = b => [b.getAttribute('aria-label') || '',
            b.getAttribute('data-testid') || '', b.getAttribute('role') || '']
            .join(' ').trim().slice(0, 48) || '-';
          const media = tag => [...document.querySelectorAll(tag)].filter(vis)
            .slice(0, 4).map(el => `${rnd(rect(el).width)}x${rnd(rect(el).height)}`).join(',');
          const btns = [...document.querySelectorAll(SEL.buttons)].filter(vis);
          return `video=[${media('video')}] canvas=[${media('canvas')}] img=[${media('img')}]`
            + ` composer=${composer() ? 1 : 0} phone=${pickPhone() ? 1 : 0}`
            + ` cover=${document.getElementById('wake-cover') ? 1 : 0}`
            + ` buttons=${btns.length} labels=[${btns.slice(0, 16).map(safe).join(' | ')}]`;
        }

        // 1本の video が通話メディアとして生きているか。トラックが
        // 取れる回はトラックだけが正で、要素の再生状態には落とさない。
        // 初版は「トラックが live でなければ再生中か」を見ていたため、
        // 終了後（track=ended）も paused=no / readyState=4 のままの
        // 要素が「再生中」で true を返し続け、終了が永遠に検出
        // できなかった（2026-12-22 09:58 実機: end clicked の2秒後に
        // track=ended、以後も diag は track=ended のまま固まった）
        function videoLive(v) {
          let tracks = null;
          try {
            const st = v.srcObject;
            if (st && st.getVideoTracks) tracks = st.getVideoTracks();
          } catch (_) { }
          if (tracks && tracks.length)
            return tracks.some(t => t && t.readyState === 'live');
          return isVideoPlaying(v);
        }

        // 通話メディアが生きているか。カードのDOMが残ったまま公式側の
        // 通話だけ終わる回がある（2026-12-22 実機ログ: end を押して
        // track=ended になってもカードが消えず、窓側の「カードが消えたら
        // 終了」が永遠に発火しなかった）。終了の合図はカードの有無だけに
        // 頼らず、メディアの終了も一緒に返す。
        // 見るのはアバターとして掴んだ要素だけだ。カード内には隠れた
        // 別の video（180x309）が同居し、通話が終わってもそちらが
        // 動き続ける回がある（同ログ others=video/moving）。全部の
        // video の OR を取ると、そちらに引きずられて永遠に live に
        // なる。アバターが video でない回（canvas/img）だけ、カード内の
        // video 全部を見る。video が1つも無いカードでは判定できない
        // ので null にし、窓側は今までどおりカードの有無で見る
        function mediaLive(card) {
          if (!card) return null;
          const videos = [...card.querySelectorAll('video')];
          if (!videos.length) return null;
          const avatar = card.querySelector('[data-wake-avatar]');
          if (avatar && avatar.tagName === 'VIDEO') return videoLive(avatar);
          return videos.some(videoLive);
        }

        // 押した直後の1回だけ、公式の表示がまだ書き換わっていなくても押した結果を返す
        let muteForced;
        const out = (card, diag) => {
          let callMuted = null, extra = '';
          if (card) {
            const st = muteForced !== undefined ? callState(card.el) : muteState(card.el);
            callMuted = muteForced !== undefined ? muteForced : st.muted;
            extra = (st.diag || 'mode=unapplied')
              + ` muted=${callMuted === null ? 'null' : callMuted}(${st.muteSource})`;
          }
          // 電話と入力欄の有無を見るのは遷移待ちの probe だけだ
          // （CallSession の WaitForChatAsync ほか。probe ではこれが
          // 判定そのものなので省けない）。通話中の apply は700msごとに
          // 走るのに、戻り値の誰も読まない欄のために全ボタンの採点と
          // 入力欄探しを毎回払っていた。start は押す直前に自分で
          // 両方とも確かめているので、ここで探し直す意味も無い
          const probe = ACTION === 'probe';
          const presented = presentedForm(card && card.el);
          return JSON.stringify({ card: !!card, callMuted,
            mediaLive: mediaLive(card && card.el),
            presented: presented.form, presentedOk: presented.ok,
            summary: ACTION === 'summary' ? callSummary() : '',
            endSearch: card ? endSearchDiag(card.el) : '',
            diag: [diag || '', extra].filter(Boolean).join(' '),
            url: location.href,
            // 一致候補が無効な回も、待ちの対象として電話ありにする。
            // ここで落とすと、開始前の待ちが別ボタン無しのまま40秒粘る
            phone: probe ? (!!pickPhone() || labeledPhone().length > 0) : false,
            composer: probe ? !!composer() : false });
        };

        // 左のチャット専用。カードも通話も見ないので、右の通話経路とは
        // pickPhone() 以外を共有しない
        if (ACTION === 'hide-phone') { window.__wakePhoneHideOff = false;
          return JSON.stringify({ diag: 'phone ' + installPhoneHide() }); }
        // 通話が終わったら左のチャットの電話ボタンを戻す。監視と
        // 受け皿の間隔実行は残るが、印を見て何もしない形になる
        if (ACTION === 'show-phone') { window.__wakePhoneHideOff = true;
          document.querySelector('[data-wake-phone-hidden]')?.removeAttribute('data-wake-phone-hidden');
          return JSON.stringify({ diag: 'phone shown' }); }
        if (ACTION === 'off') { clearOurs(); return out(pickCard(), 'off'); }
        if (ACTION === 'probe') return out(null, 'probe');
        if (ACTION === 'summary') { const c = pickCard(); return out(c, 'summary'); }
        if (ACTION === 'state') { const c = pickCard(); return out(c, c ? 'card' : 'no card'); }
        if (ACTION === 'end') { const c = pickCard(); const e = c && markButtons(c.el).end;
          if (e && !e.disabled) e.click();
          return out(c, e ? (e.disabled ? 'end button disabled' : 'end clicked') : 'no end button'); }
        if (ACTION === 'call-mute') {
          const c = pickCard();
          if (!c) return out(null, 'call-mute: no card');
          const b = markButtons(c.el).mute;
          if (!b) return out(c, 'call-mute: no mute button');
          if (b.disabled) return out(c, 'call-mute: mute button disabled');
          const st = callState(c.el), before = readMuteDom(b);
          b.click(); st.mutePresses++;
          const after = readMuteDom(b);
          if (after && (!before || after.v !== before.v)) { st.muted = after.v; st.muteSource = after.src; }
          else if (before) { st.muted = !before.v; st.muteSource = 'press'; }
          // 読めない回は押した回数で数える。1回目でミュートに入ったとみなす
          else { st.muted = st.muted === null ? true : !st.muted; st.muteSource = 'press'; }
          muteForced = st.muted;
          return out(c, 'call-mute clicked presses=' + st.mutePresses);
        }
        if (ACTION === 'phone-log') {
          // 記録だけ。候補の条件も点数も pickPhone も変えない
          const box = b => { const r = rect(b); return {
            label: (label(b) || '').slice(0, 40),
            top: rnd(r.top), left: rnd(r.left), w: rnd(r.width), h: rnd(r.height),
            off: !!b.disabled, score: Math.round(scorePhone(b)), parts: phoneParts(b) }; };
          const why = b => {
            const miss = [];
            if (isOurs(b)) miss.push('ours');
            const r = rect(b);
            if (!(r.top < Math.min(dip(DIM.phoneTopLimitDip), innerHeight * 0.3) && r.bottom > 0)) miss.push('top');
            if (!(r.width >= Math.max(4, dip(DIM.phoneMinDip)) && r.width <= dip(DIM.phoneMaxDip)
              && r.height >= Math.max(4, dip(DIM.phoneMinDip)) && r.height <= dip(DIM.phoneMaxDip))) miss.push('size');
            if (!shown(b)) miss.push('hidden');
            return miss;
          };
          const rejected = [];
          for (const b of document.querySelectorAll(SEL.buttons)) {
            if (!RE.call.test(label(b))) continue;
            const miss = why(b);
            if (miss.length) rejected.push({ ...box(b), why: miss.join(',') });
          }
          const picked = pickPhone();
          return JSON.stringify({ w: innerWidth, h: innerHeight,
            picked: picked ? box(picked.el) : null,
            cands: phoneCandidates().map(box), rejected });
        }
        if (ACTION === 'start') {
          const c = pickCard(); if (c) return out(c, 'card already there');
          if (window.__wakeMuted) return out(null, 'muted: call not started');
          // 押す直前の門。C#の確認からここまでの間に画面が入れ替わっていても、
          // 間違ったチャットでは絶対に押さない。
          if (P.chatId && !decodeURIComponent(location.href).toLowerCase().includes(P.chatId.toLowerCase()))
            return out(null, 'gate failed: not the call chat');
          if (!composer()) return out(null, 'gate failed: no composer');
          const labeled = labeledPhone();
          if (labeled.length && labeled.every(b => b.disabled))
            return out(null, 'phone disabled label=' + ((label(labeled[0]) || '-').slice(0, 40))
              + ' n=' + labeled.length);
          const p = pickPhone();
          if (!p) return out(null, 'no phone button');
          p.el.click();
          return out(null, 'phone clicked score=' + p.score);
        }
        const c = pickCard();
        if (c) { showCall(c.el, ACTION === 'apply-card'); return out(c, 'card score=' + c.score); }
        if (!document.getElementById('wake-backdrop')) clearOurs();
        return out(null, 'no card');
        """;
}

