// CallScript.Js の机上検証。実機のDOMは見られないので、カードの作りを模した
// フィクスチャ（video＋ピル、canvas、img、アバター無し、作りが変わった版ほか）で
// 本物のJSをそのまま走らせる。
//
//   node tests/call-script/run.mjs
//
// C# の生文字列からJSを取り出すので、写しがずれることはない。
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { El, Document, computedStyle } from './dom.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const cs = readFileSync(join(root, 'src/WakeMuse/Services/CallScript.cs'), 'utf8');
const m = cs.match(/internal const string Js = """\n([\s\S]*?)\n\s*""";/);
if (!m) { console.error('CallScript.Js を取り出せません'); process.exit(2); }
const JS = m[1];
const tm = cs.match(/internal const string TitleJs = """\n([\s\S]*?)\n\s*""";/);
if (!tm) { console.error('CallScript.TitleJs を取り出せません'); process.exit(2); }
const TITLE_JS = tm[1];
const DEFS = JSON.parse(readFileSync(join(root, 'definitions/ui-definitions.json'), 'utf8'));

const h = (tag, attrs = {}, opts = {}, children = []) => new El(tag, attrs, opts, children);
const R = (left, top, width, height) => ({ left, top, width, height });
const RED = { backgroundColor: 'rgb(220, 38, 38)' };
const BLACK = [0, 0, 0, 255], CREAM = [240, 225, 200, 255];

function svgPhone() {
  return h('svg', {}, { rect: R(0, 0, 20, 20) },
    [h('path', { d: 'M22 16.92v3a2 2 0 0 1-2.18 2' }, { rect: R(0, 0, 20, 20) })]);
}
function btn(label, rect, opts = {}) {
  const attrs = { ...(label ? { 'aria-label': label } : {}), ...(opts.attrs || {}) };
  return h('button', attrs, { rect, css: opts.css || {}, onClick: opts.onClick, disabled: opts.disabled },
    opts.children || [h('svg', {}, { rect: R(rect.left + 8, rect.top + 8, 20, 20) })]);
}
// ミュートのラベルが公式側で入れ替わる作り
const toggleLabel = (off, on) => b =>
  b.setAttribute('aria-label', b.getAttribute('aria-label') === off ? on : off);

// 実機スクショ（09-in-call.jpg）の形。160x274の黒いカードに映像が全面、
// 下にスピーカー・マイク・赤い受話器のピルが重なっている
function videoCard(o = {}) {
  const x = 250, y = 400;
  const video = h('video', { class: 'h-full w-full object-cover' },
    { rect: R(x, y, 160, 274), readyState: o.readyState ?? 4, videoWidth: o.videoWidth ?? 360,
      videoHeight: 616, __sample: o.sample ?? BLACK, __tainted: !!o.tainted });
  const wrapper = h('div', { class: 'absolute inset-0 overflow-hidden rounded-3xl' },
    { rect: R(x, y, 160, 274), css: { position: 'absolute' } }, [video]);
  const shade = h('div', { class: 'gradient' }, { rect: R(x, y + 200, 160, 74), css: { position: 'absolute' } });
  const name = h('div', {}, { rect: R(x + 12, y + 10, 60, 18), text: 'Muse' });
  const speaker = btn(o.speakerLabel ?? 'Speaker', R(x + 22, y + 222, 36, 36));
  const mute = btn(o.muteLabel ?? 'Mute microphone', R(x + 62, y + 222, 36, 36),
    { onClick: o.muteClick ?? toggleLabel('Mute microphone', 'Unmute microphone'), attrs: o.muteAttrs });
  const end = btn(o.endLabel ?? 'End call', R(x + 102, y + 222, 36, 36),
    { css: RED, children: [svgPhone()] });
  const pill = h('div', { class: 'controls' },
    { rect: R(x + 14, y + 214, 132, 52), css: { position: 'absolute', backgroundColor: 'rgb(30,30,34)' } },
    o.buttons || [speaker, mute, end]);
  const card = h('div', { class: 'voice-video-card' },
    { rect: R(x, y, 160, 274), css: { position: 'fixed', backgroundColor: 'rgb(0,0,0)' } },
    [wrapper, shade, name, pill]);
  return { card, video, wrapper, shade, name, pill, speaker, mute, end, x, y };
}

function makePage(card, o = {}) {
  const win = { innerWidth: o.w ?? 430, innerHeight: o.h ?? 700 };
  const doc = new Document(win);
  const phone = btn('Call', R(380, 10, 36, 36), { children: [svgPhone()] });
  const header = h('div', {}, { rect: R(0, 0, 430, 56) }, [phone]);
  const chat = h('div', {}, { rect: R(0, 56, 430, 560), text: 'チャット本文' });
  const composer = h('textarea', { 'aria-label': 'Message' }, { rect: R(20, 640, 390, 44) });
  const spacer = h('span', {}, { rect: R(0, 0, 1, 1) });
  const tail = h('span', {}, { rect: R(0, 0, 1, 1) });
  const portal = h('div', { id: 'portal' }, { rect: R(0, 0, 0, 0) },
    card ? [spacer, card, tail] : [spacer, tail]);
  for (const el of [header, chat, composer, portal]) doc.body.appendChild(el);
  const location = { href: 'https://muse.ai/thread/abc123', origin: 'https://muse.ai',
    pathname: '/thread/abc123', search: '' };
  const fn = new Function('ACTION', 'P', 'D', 'document', 'window', 'location',
    'getComputedStyle', 'innerWidth', 'innerHeight', 'URL', JS);
  const run = (action = 'apply', p = {}, defs = o.defs || DEFS) => JSON.parse(fn(action,
    { zoom: 1, muted: false, guard: true, chatId: 'abc123', ...p }, defs,
    doc, win, location, computedStyle, win.innerWidth, win.innerHeight, URL));
  return { doc, win, run, portal, phone, header, chat, composer, location,
    style: () => doc.getElementById('wake-style')?.textContent || '' };
}
const rule = (css, name) => css.match(new RegExp('\\[data-wake-' + name + '\\]\\{([^}]*)\\}'))?.[1] || '';

let pass = 0, fail = 0;
function test(name, fn) {
  try { fn(); pass++; console.log('  ok  ' + name); }
  catch (e) { fail++; console.log('  NG  ' + name + '\n      ' + e.message); }
}
function assert(c, msg) { if (!c) throw new Error(msg || 'assert'); }
function eq(a, b, msg) { if (a !== b) throw new Error(`${msg || ''} 期待=${JSON.stringify(b)} 実際=${JSON.stringify(a)}`); }
function has(s, sub, msg) { if (!String(s).includes(sub)) throw new Error(`${msg || ''} 「${sub}」が無い: ${s}`); }
function hasnt(s, sub, msg) { if (String(s).includes(sub)) throw new Error(`${msg || ''} 「${sub}」が残っている: ${s}`); }

console.log('アバター表示');
test('video＋ピル: 枠とピルが消え、映像そのものが拡がる', () => {
  const f = videoCard(); const p = makePage(f.card);
  const r = p.run('apply');
  console.log('      diag: ' + r.diag);
  eq(r.card, true); has(r.diag, 'mode=avatar'); has(r.diag, 'avatar=video');
  assert(f.video.hasAttribute('data-wake-avatar'), 'videoに印が無い');
  assert(f.wrapper.hasAttribute('data-wake-keep'), '祖先が残っていない');
  for (const el of [f.pill, f.shade, f.name]) assert(el.hasAttribute('data-wake-hidden'), '隠れていない要素がある');
  // DOMでは動かしていない（videoの再親付けは再生を止める恐れ）
  eq(f.video.parentElement, f.wrapper, 'アバターの親が変わった');
  const css = p.style();
  has(rule(css, 'avatar'), 'width:380.7px', 'アバターの寸法');
  has(rule(css, 'avatar'), 'height:652px', 'アバターの寸法');
  hasnt(css, 'scale(', 'transform scaleで拡げている');
  hasnt(css, 'object-fit', 'object-fitに触っている');
  has(css, '[data-wake-card]::before', '疑似要素を消していない');
  has(rule(css, 'card'), 'background:transparent'); has(rule(css, 'card'), 'box-shadow:none');
  has(rule(css, 'keep'), 'border-radius:0');
  // 縦横比は元の箱のまま
  const w = parseFloat(rule(css, 'avatar').match(/width:([\d.]+)px/)[1]);
  const hh = parseFloat(rule(css, 'avatar').match(/height:([\d.]+)px/)[1]);
  assert(Math.abs(w / hh - 160 / 274) < 0.002, `縦横比がずれた ${w}x${hh}`);
});
test('黒背景: カード自体に screen が掛かる（子ではない）', () => {
  const f = videoCard(); const p = makePage(f.card);
  const r = p.run('apply');
  has(r.diag, 'screen=yes'); has(r.diag, 'sample=dark(0,0,0,0)');
  has(rule(p.style(), 'card'), 'mix-blend-mode:screen');
  hasnt(rule(p.style(), 'avatar'), 'mix-blend-mode');
  hasnt(rule(p.style(), 'keep'), 'mix-blend-mode');
});
test('横長の窓でも収まって縦横比が保たれる', () => {
  const f = videoCard(); const p = makePage(f.card, { w: 900, h: 500 });
  p.run('apply');
  has(rule(p.style(), 'avatar'), 'height:452px');
});
test('canvas版（日本語ラベル、平たい波形つき）', () => {
  const x = 250, y = 400;
  const canvas = h('canvas', { class: 'character' },
    { rect: R(x, y, 160, 200), width: 360, height: 450, __sample: [10, 10, 14, 255] });
  const wave = h('canvas', {}, { rect: R(x, y + 200, 160, 50), width: 360, height: 100, __sample: BLACK });
  const speaker = btn('スピーカー', R(x + 22, y + 226, 36, 36));
  const mute = btn('ミュート', R(x + 62, y + 226, 36, 36), { onClick: toggleLabel('ミュート', 'ミュートを解除') });
  const end = btn('通話を終了', R(x + 102, y + 226, 36, 36), { css: RED });
  const card = h('div', {}, { rect: R(x, y, 160, 274), css: { position: 'fixed' } },
    [h('div', {}, { rect: R(x, y, 160, 200) }, [canvas]), wave,
     h('div', {}, { rect: R(x + 14, y + 218, 132, 52) }, [speaker, mute, end])]);
  const p = makePage(card);
  const r = p.run('apply');
  console.log('      diag: ' + r.diag);
  has(r.diag, 'avatar=canvas'); assert(canvas.hasAttribute('data-wake-avatar'));
  assert(wave.hasAttribute('data-wake-hidden'), '波形が残っている');
  has(r.diag, 'screen=yes');
  eq(r.callMuted, false, '日本語ラベル');
  const m1 = p.run('call-mute');
  eq(mute.clicks, 1); eq(m1.callMuted, true, 'ミュートを解除＝ミュート中');
  eq(p.run('call-mute').callMuted, false);
});
test('img版（小さなアイコン画像つき、明るい背景）', () => {
  const x = 250, y = 400;
  const img = h('img', { class: 'avatar', alt: 'Jolly', src: '/jolly.png' },
    { rect: R(x + 20, y + 30, 120, 120), complete: true, naturalWidth: 480, __sample: [235, 230, 220, 255] });
  const icon = () => h('img', { src: '/icon.svg' }, { rect: R(x + 30, y + 230, 20, 20), complete: true, naturalWidth: 20 });
  const speaker = btn('Speaker', R(x + 22, y + 222, 36, 36), { children: [icon()] });
  const mute = btn('Mute', R(x + 62, y + 222, 36, 36), { children: [icon()], onClick: toggleLabel('Mute', 'Unmute') });
  const end = btn('End call', R(x + 102, y + 222, 36, 36), { css: RED, children: [icon()] });
  const card = h('div', {}, { rect: R(x, y, 160, 274), css: { position: 'fixed' } },
    [h('div', {}, { rect: R(x, y, 160, 180) }, [img]),
     h('div', {}, { rect: R(x + 14, y + 214, 132, 52) }, [speaker, mute, end])]);
  const p = makePage(card);
  const r = p.run('apply');
  console.log('      diag: ' + r.diag);
  has(r.diag, 'avatar=img'); assert(img.hasAttribute('data-wake-avatar'));
  has(r.diag, 'screen=no'); has(r.diag, 'sample=light(');
  hasnt(p.style(), 'mix-blend-mode', '明るい背景にscreenを掛けた');
});
test('ぼかした背景の写しより本物を選ぶ', () => {
  const x = 250, y = 400;
  const bg = h('canvas', {}, { rect: R(x, y, 160, 274), width: 360, height: 616,
    css: { filter: 'blur(20px)', opacity: '0.6' }, __sample: BLACK });
  const img = h('img', { class: 'avatar', alt: 'Jolly' },
    { rect: R(x + 20, y + 40, 120, 140), complete: true, naturalWidth: 480, __sample: BLACK });
  const card = h('div', {}, { rect: R(x, y, 160, 274), css: { position: 'fixed' } },
    [bg, h('div', {}, { rect: R(x, y, 160, 200) }, [img]),
     h('div', {}, { rect: R(x + 14, y + 214, 132, 52) },
       [btn('Speaker', R(x + 22, y + 222, 36, 36)), btn('Mute', R(x + 62, y + 222, 36, 36)),
        btn('End call', R(x + 102, y + 222, 36, 36), { css: RED })])]);
  const p = makePage(card);
  has(p.run('apply').diag, 'avatar=img');
});
test('作りが変わった版（深い入れ子・見出し・ラベル無しの終了）', () => {
  const x = 230, y = 360;
  const video = h('video', { class: 'stage-media' },
    { rect: R(x + 18, y + 60, 144, 210), readyState: 4, videoWidth: 320, __sample: [4, 4, 6, 255] });
  const deep = h('div', {}, { rect: R(x + 10, y + 52, 160, 226) },
    [h('div', {}, { rect: R(x + 14, y + 56, 152, 218) },
      [h('div', {}, { rect: R(x + 18, y + 60, 144, 210) }, [video])])]);
  const speaker = btn('Audio output', R(x + 16, y + 10, 34, 34));
  const mute = btn('Microphone', R(x + 58, y + 10, 34, 34));
  const end = btn('', R(x + 100, y + 10, 34, 34), { css: RED, children: [svgPhone()] });
  const card = h('section', { class: 'call-stage' }, { rect: R(x, y, 180, 300), css: { position: 'fixed' } },
    [h('div', {}, { rect: R(x, y, 180, 50), text: 'Muse と通話中' }, [speaker, mute, end]),
     deep, h('span', {}, { rect: R(x + 140, y + 270, 30, 16), text: 'LIVE' })]);
  const p = makePage(card);
  const r = p.run('apply');
  console.log('      diag: ' + r.diag);
  has(r.diag, 'mode=avatar'); has(r.diag, 'end=ok'); has(r.diag, 'muteBtn=ok');
  eq(r.callMuted, null, '「Microphone」だけでは分からない');
  eq(p.run('call-mute').callMuted, true, '1回押した');
  eq(p.run('apply').callMuted, true, '押した回数を覚えている');
  eq(p.run('call-mute').callMuted, false, '2回目で戻る');
  p.run('end'); eq(end.clicks, 1, '赤い終了ボタンを押せていない');
});

console.log('ボタンとミュート');
test('隠した後も終了とマイクが押せる（一番の落とし穴）', () => {
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply');
  eq(f.end.getBoundingClientRect().width, 0, 'フィクスチャ上、隠れたボタンは箱0のはず');
  const m = p.run('call-mute');
  console.log('      diag: ' + m.diag);
  eq(f.mute.clicks, 1); eq(m.callMuted, true);
  eq(p.run('call-mute').callMuted, false);
  eq(f.speaker.clicks, 0, 'スピーカーを押した');
  const e = p.run('end');
  has(e.diag, 'end clicked'); eq(f.end.clicks, 1);
});
test('隠れたピルの中でボタンが作り直されても拾う', () => {
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply');
  for (const b of [...f.pill.children]) b.remove();
  const speaker = btn('Speaker', R(f.x + 22, f.y + 222, 36, 36));
  const mute = btn('Mute microphone', R(f.x + 62, f.y + 222, 36, 36),
    { onClick: toggleLabel('Mute microphone', 'Unmute microphone') });
  const end = btn('End call', R(f.x + 102, f.y + 222, 36, 36), { css: RED });
  for (const b of [speaker, mute, end]) f.pill.appendChild(b);
  eq(end.getBoundingClientRect().width, 0, '新しいボタンも隠れた枝の中');
  eq(p.run('call-mute').callMuted, true); eq(mute.clicks, 1);
  p.run('end'); eq(end.clicks, 1); eq(f.end.clicks, 0, '古い節を押した');
});
test('ピルごと作り直されたら次のapplyで隠し直す', () => {
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply');
  f.pill.remove();
  const end = btn('End call', R(f.x + 102, f.y + 222, 36, 36), { css: RED });
  const pill = h('div', {}, { rect: R(f.x + 14, f.y + 214, 132, 52) },
    [btn('Speaker', R(f.x + 22, f.y + 222, 36, 36)), btn('Mute', R(f.x + 62, f.y + 222, 36, 36)), end]);
  f.card.appendChild(pill);
  p.run('apply');
  assert(pill.hasAttribute('data-wake-hidden'), '新しいピルが見えたまま');
  p.run('end'); eq(end.clicks, 1);
});
test('aria-pressed（表示の書き換えが遅れる回も）', () => {
  const f = videoCard({ muteLabel: 'Mute', muteAttrs: { 'aria-pressed': 'false' }, muteClick: () => {} });
  const p = makePage(f.card);
  eq(p.run('apply').callMuted, false);
  const m = p.run('call-mute');
  eq(m.callMuted, true, '表示が古いままでも押した結果を返す');
  has(m.diag, 'muted=true(press)');
  f.mute.setAttribute('aria-pressed', 'true');
  const r = p.run('apply');
  eq(r.callMuted, true); has(r.diag, 'muted=true(pressed)');
});
test('マイクそのもののトグルは押下＝マイクが入っている', () => {
  const f = videoCard({ muteLabel: 'Microphone', muteAttrs: { 'aria-pressed': 'true' }, muteClick: () => {} });
  const p = makePage(f.card);
  const r = p.run('apply');
  eq(r.callMuted, false); has(r.diag, 'mic-pressed');
});
test('ラベルが無くても、終了とスピーカーを除いて1つならマイク', () => {
  const f = videoCard({ muteLabel: '', muteClick: () => {} });
  const p = makePage(f.card);
  has(p.run('apply').diag, 'muteBtn=ok');
  p.run('call-mute'); eq(f.mute.clicks, 1);
});
test('決められない回はマイクを押さない', () => {
  const f = videoCard({ speakerLabel: '', muteLabel: '', endLabel: '', muteClick: () => {} });
  const p = makePage(f.card);
  const r = p.run('apply');
  has(r.diag, 'muteBtn=none'); eq(r.callMuted, null);
  has(p.run('call-mute').diag, 'no mute button');
  eq(f.mute.clicks + f.speaker.clicks, 0, '当てずっぽうで押した');
  p.run('end'); eq(f.end.clicks, 1, '赤い終了は分かる');
});
test('マイクのボタンが無いカードでも通話は切れる', () => {
  const x = 250, y = 400;
  const f = videoCard();
  f.mute.remove();
  const p = makePage(f.card);
  const r = p.run('apply');
  has(r.diag, 'muteBtn=none'); eq(r.callMuted, null);
  p.run('end'); eq(f.end.clicks, 1);
});
test('通話中の遷移ガードはカードの中を通す', () => {
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply');
  const fn = p.doc.listeners.find(l => l.type === 'click').fn;
  const ev = target => ({ isTrusted: true, target, clientY: 10, stopped: false,
    preventDefault() { this.stopped = true; }, stopPropagation() {} });
  const inside = ev(f.video); fn(inside);
  eq(inside.stopped, false, 'カードの中のクリックを止めた');
  const outside = ev(p.phone); fn(outside);
  eq(outside.stopped, true, '上端の帯を通した');
});

console.log('黒背景の標本');
test('まだ描けていない映像は通常表示、描けたら途中で切り替わる', () => {
  const f = videoCard({ readyState: 1, videoWidth: 0 });
  const p = makePage(f.card);
  const r1 = p.run('apply');
  has(r1.diag, 'mode=avatar'); has(r1.diag, 'screen=no'); has(r1.diag, 'sample=not-ready');
  hasnt(p.style(), 'mix-blend-mode');
  f.video.readyState = 4; f.video.videoWidth = 360;
  const r2 = p.run('apply');
  has(r2.diag, 'screen=yes'); has(rule(p.style(), 'card'), 'mix-blend-mode:screen');
});
test('CORSで汚染されたら通常表示のまま、アバターは出す', () => {
  const f = videoCard({ tainted: true }); const p = makePage(f.card);
  const r = p.run('apply');
  console.log('      diag: ' + r.diag);
  has(r.diag, 'mode=avatar'); has(r.diag, 'sample=tainted'); has(r.diag, 'screen=no');
  hasnt(p.style(), 'mix-blend-mode');
});
test('透明な四隅にはscreenを掛けない', () => {
  const f = videoCard({ sample: [0, 0, 0, 0] }); const p = makePage(f.card);
  const r = p.run('apply');
  has(r.diag, 'sample=transparent'); hasnt(p.style(), 'mix-blend-mode');
});
test('腕が隅に1つ入っても黒とみなし、決めたら戻さない', () => {
  const f = videoCard({ sample: [BLACK, BLACK, BLACK, CREAM] });
  const p = makePage(f.card);
  has(p.run('apply').diag, 'screen=yes');
  f.video.__sample = [CREAM, CREAM, CREAM, CREAM];
  const r = p.run('apply');
  has(r.diag, 'screen=yes', '動いた拍子に通常表示へ戻った');
});

test('始まった直後の真っ黒なコマでは決めない', () => {
  const f = videoCard();
  f.video.__center = BLACK;
  const p = makePage(f.card);
  const r1 = p.run('apply');
  has(r1.diag, 'sample=blank(0,0,0,0)'); has(r1.diag, 'screen=no');
  f.video.__center = CREAM;
  has(p.run('apply').diag, 'screen=yes', 'キャラが出たら黒と決まる');
});

console.log('受け皿と後始末');
test('アバターが無い回は今までのカード表示へ落ちる', () => {
  const x = 250, y = 400;
  const icon = () => h('img', { src: '/i.svg' }, { rect: R(x + 30, y + 230, 20, 20), complete: true, naturalWidth: 20 });
  const end = btn('End call', R(x + 102, y + 222, 36, 36), { css: RED, children: [icon()] });
  const mute = btn('Mute microphone', R(x + 62, y + 222, 36, 36),
    { children: [icon()], onClick: toggleLabel('Mute microphone', 'Unmute microphone') });
  const card = h('div', { class: 'voice-video-card' }, { rect: R(x, y, 160, 274), css: { position: 'fixed' } },
    [h('div', {}, { rect: R(x + 60, y + 100, 40, 40), text: '接続しています' }),
     h('div', {}, { rect: R(x + 14, y + 214, 132, 52) },
       [btn('Speaker', R(x + 22, y + 222, 36, 36), { children: [icon()] }), mute, end])]);
  const p = makePage(card);
  const r = p.run('apply');
  console.log('      diag: ' + r.diag);
  has(r.diag, 'mode=card'); has(r.diag, 'avatar=none'); has(r.diag, 'best=img gate=small');
  has(p.style(), 'scale('); hasnt(p.style(), 'data-wake-hidden');
  eq(p.run('call-mute').callMuted, true, 'カード表示でもマイクは押せる');
  p.run('end'); eq(end.clicks, 1);
});
test('アバターが遅れて現れたらカード表示から切り替わる', () => {
  const x = 250, y = 400;
  const icon = () => h('img', { src: '/i.svg' }, { rect: R(x + 30, y + 230, 20, 20), complete: true, naturalWidth: 20 });
  const stage = h('div', {}, { rect: R(x, y, 160, 274) });
  const card = h('div', { class: 'voice-video-card' }, { rect: R(x, y, 160, 274), css: { position: 'fixed' } },
    [stage, h('div', {}, { rect: R(x + 14, y + 214, 132, 52) },
      [btn('Speaker', R(x + 22, y + 222, 36, 36), { children: [icon()] }),
       btn('Mute', R(x + 62, y + 222, 36, 36), { children: [icon()] }),
       btn('End call', R(x + 102, y + 222, 36, 36), { css: RED, children: [icon()] })])]);
  const p = makePage(card);
  has(p.run('apply').diag, 'mode=card');
  stage.appendChild(h('video', {}, { rect: R(x, y, 160, 274), readyState: 4, videoWidth: 360, __sample: BLACK }));
  const r = p.run('apply');
  has(r.diag, 'mode=avatar'); has(r.diag, 'box=160x274>', '拡がった箱を元の寸法と間違えた');
  hasnt(p.style(), 'scale(');
});
test('後始末で印・CSS・置き場が全部戻り、次の通話が素直に始まる', () => {
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply'); p.run('call-mute');
  p.run('off');
  eq(f.card.parentElement, p.portal, 'カードが元の親に戻っていない');
  eq(p.portal.children.indexOf(f.card), 1, '元の並びに戻っていない');
  eq(p.portal.childNodes.filter(n => n.nodeType === 8).length, 0, 'コメントの置き場が残っている');
  eq(p.doc.getElementById('wake-style'), null); eq(p.doc.getElementById('wake-backdrop'), null);
  for (const a of ['data-wake-card','data-wake-avatar','data-wake-keep','data-wake-hidden','data-wake-end','data-wake-mute'])
    eq(p.doc.querySelectorAll('[' + a + ']').length, 0, a + ' が残っている');
  eq(f.card.dataset.wakeW, undefined, '元の寸法の覚え書きが残っている');
  const r = p.run('apply');
  has(r.diag, 'mode=avatar'); has(r.diag, 'screen=yes');
  eq(p.run('call-mute').callMuted, false, '前回の押した回数を持ち込んだ（今はミュート中→解除）');
});
test('カードが消えても背景の面は残り、offで片付く', () => {
  // 窓側が列を畳むまでの間に裏の会話が見えないため（2026-12-22 作者）
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply');
  f.card.remove();
  const r = p.run('apply');
  eq(r.card, false);
  if (!p.doc.getElementById('wake-backdrop')) throw new Error('背景の面が消えた');
  p.run('off');
  eq(p.doc.getElementById('wake-backdrop'), null);
  eq(p.portal.childNodes.filter(n => n.nodeType === 8).length, 0);
});
test('旧版の定義キャッシュでも機能ごと死なない', () => {
  const defs = JSON.parse(JSON.stringify(DEFS));
  delete defs.vocabulary.unmuteAction; delete defs.vocabulary.muteAction;
  delete defs.selectors.avatarCandidates;
  for (const k of Object.keys(defs.dimensions)) if (k.startsWith('avatar')) delete defs.dimensions[k];
  for (const k of Object.keys(defs.weights)) if (k.startsWith('avatar') || k.startsWith('mute')) delete defs.weights[k];
  delete defs.thresholds.muteMinScore; delete defs.thresholds.avatarDarkMaxLuminance;
  const f = videoCard(); const p = makePage(f.card, { defs });
  const r = p.run('apply');
  has(r.diag, 'mode=avatar'); has(r.diag, 'screen=yes');
  eq(p.run('call-mute').callMuted, true);
});
test('開始の門は今までどおり', () => {
  const p = makePage(null);
  has(p.run('start').diag, 'phone clicked'); eq(p.phone.clicks, 1);
  const q = makePage(null);
  has(q.run('start', { chatId: 'other' }).diag, 'gate failed'); eq(q.phone.clicks, 0);
  const s = makePage(null);
  has(s.run('start', { muted: true }).diag, 'muted'); eq(s.phone.clicks, 0);
  has(makePage(null).run('call-mute').diag, 'no card');
});

console.log('動きの測定と乗り換え');
// 2026-12-20 の実機回（掴んでいるのは ready な video で、目には静止画）を
// 受けた診断。次回ログだけで、止まっているのか、再生されているのに絵が
// 静止なのか、別の要素が動いているのかを割れる形になっているかを見る
const streamOf = (o = {}) => ({ getVideoTracks: () => [
  { readyState: o.readyState || 'live', muted: !!o.muted, enabled: o.enabled !== false }] });
function armRvfc(v) {
  v.requestVideoFrameCallback = cb => { v.__rvfcCb = cb; return 1; };
  v.__fire = n => { for (let i = 0; i < n; i++) v.__rvfcCb?.(); };
}
function mediaCard(stageChildren, o = {}) {
  const x = 250, y = 400;
  const stage = h('div', {}, { rect: R(x, y, 160, 274) }, stageChildren);
  const plain = !!o.plainButtons;
  const speaker = btn(plain ? '' : 'Speaker', R(x + 22, y + 222, 36, 36));
  const mute = btn(plain ? '' : 'Mute microphone', R(x + 62, y + 222, 36, 36),
    { onClick: toggleLabel('Mute microphone', 'Unmute microphone') });
  const end = plain ? btn('', R(x + 102, y + 222, 36, 36))
    : btn('End call', R(x + 102, y + 222, 36, 36), { css: RED, children: [svgPhone()] });
  const pill = h('div', { class: 'controls' },
    { rect: R(x + 14, y + 214, 132, 52), css: { position: 'absolute' } }, [speaker, mute, end]);
  const card = h('div', { class: 'voice-video-card' },
    { rect: R(x, y, 160, 274), css: { position: 'fixed' } }, [stage, pill]);
  return { card, stage, pill, speaker, mute, end, x, y };
}
const fullVideo = (x, y, o = {}) => h('video', {},
  { rect: R(x, y, 160, 274), readyState: 4, videoWidth: 360, videoHeight: 616,
    paused: false, currentTime: 1, __sample: BLACK, ...o });
const fullCanvas = (x, y, o = {}) => h('canvas', {},
  { rect: R(x, y, 160, 274), width: 360, height: 616, __sample: BLACK, ...o });

test('動いているvideo: 再生位置・フレーム数・画素の変化が1行に残り、診断は連投にならない', () => {
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1, srcObject: streamOf() });
  armRvfc(f.video);
  const p = makePage(f.card);
  const r1 = p.run('apply', { now: 0 });
  has(r1.diag, 'move=kept'); has(r1.diag, 'motion=probing ct=1.00');
  has(r1.diag, 'rs=4 paused=no'); has(r1.diag, 'src=stream track=live');
  f.video.currentTime = 4.1; f.video.__fire(90); f.video.__center = [40, 80, 180, 255];
  const r2 = p.run('apply', { now: 3100 });
  console.log('      diag: ' + r2.diag);
  has(r2.diag, 'motion=moving ct=+3.10/3.1s frames=+90');
  assert(!/pix=0\b/.test(r2.diag), '画素の変化が残っていない: ' + r2.diag);
  has(r2.diag, 'others=none');
  // 判定が同じ間は診断が変わらない（C# は変わったときだけログに書く）
  f.video.currentTime = 4.4; f.video.__fire(9);
  eq(p.run('apply', { now: 3400 }).diag, r2.diag, '診断が毎回変わっている');
});
test('再生は進むのに絵が静止: playing-static として割れる', () => {
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1, srcObject: streamOf() });
  armRvfc(f.video);
  const p = makePage(f.card);
  p.run('apply', { now: 0 });
  f.video.currentTime = 4.1; f.video.__fire(90);
  const r = p.run('apply', { now: 3100 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'motion=playing-static'); has(r.diag, 'pix=0');
  has(r.diag, 'track=live');
  // その後で絵が動き出したら、遷移として診断が変わる
  f.video.__center = [40, 80, 180, 255]; f.video.currentTime = 7.2; f.video.__fire(90);
  has(p.run('apply', { now: 6200 }).diag, 'motion=moving');
});
test('再生位置が進まない: paused と stalled を分ける', () => {
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1, srcObject: streamOf({ muted: true }) });
  armRvfc(f.video);
  const p = makePage(f.card);
  p.run('apply', { now: 0 });
  const r = p.run('apply', { now: 3100 });
  has(r.diag, 'motion=stalled ct=+0.00'); has(r.diag, 'frames=+0');
  has(r.diag, 'track=live/muted');

  const g = videoCard();
  Object.assign(g.video, { paused: true, currentTime: 1, srcObject: streamOf(), __playReject: true });
  armRvfc(g.video);
  const q = makePage(g.card);
  has(q.run('apply', { now: 0 }).diag, 'move=was-paused');
  const s = q.run('apply', { now: 3100 });
  console.log('      diag: ' + s.diag);
  has(s.diag, 'motion=paused'); has(s.diag, 'paused=yes');
  assert(g.video.playCalls >= 1, '再生を試みていない');
  assert(!g.video.muted, '消音してまで再生しようとした');
});
test('カードの移動で止まったvideoはその場で戻し、診断に犯人が残る', () => {
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1, __pauseOnMove: true });
  const p = makePage(f.card);
  const r = p.run('apply', { now: 0 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'move=paused-it');
  eq(f.video.paused, false, '移動で止まったまま');
  eq(f.video.playCalls, 1);
});
test('先に静止画、隠した枝の中へ後からvideo: 乗り換える', () => {
  const x = 250, y = 400;
  const img = h('img', { class: 'avatar', alt: 'Jolly' },
    { rect: R(x, y, 160, 274), complete: true, naturalWidth: 480, __sample: BLACK });
  const f = mediaCard([img]);
  const p = makePage(f.card);
  has(p.run('apply', { now: 0 }).diag, 'avatar=img');
  const video = fullVideo(x, y);
  f.pill.appendChild(video);   // 箱が0の枝の中。同一性で拾えなければ気づけない
  const r = p.run('apply', { now: 700 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'avatar=video'); has(r.diag, 'switch=img>video');
  assert(video.hasAttribute('data-wake-avatar'));
  p.run('end'); eq(f.end.clicks, 1, '乗り換え後も終了が押せる');
});
test('掴んだvideoの絵が静止で、別のcanvasが動いていたら乗り換える', () => {
  const x = 250, y = 400;
  const video = fullVideo(x, y, { srcObject: streamOf() });
  const canvas = fullCanvas(x, y);
  const f = mediaCard([video, canvas]);
  const p = makePage(f.card);
  has(p.run('apply', { now: 0 }).diag, 'avatar=video');
  video.currentTime = 4.1;
  canvas.__center = [40, 80, 180, 255];
  const r = p.run('apply', { now: 3100 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'motion=playing-static'); has(r.diag, 'others=canvas:160x274/moving');
  const s = p.run('apply', { now: 3200 });
  has(s.diag, 'avatar=canvas'); has(s.diag, 'switch=video>canvas');
  assert(canvas.hasAttribute('data-wake-avatar'));
  p.run('end'); eq(f.end.clicks, 1);
});
test('止まっているvideoよりcanvasを先に選ぶ', () => {
  const x = 250, y = 400;
  const f = mediaCard([fullVideo(x, y, { paused: true }), fullCanvas(x, y)]);
  has(makePage(f.card).run('apply', { now: 0 }).diag, 'avatar=canvas');
});
test('終了ボタンが特定できない間は公式カードのまま、特定できたら進む', () => {
  const x = 250, y = 400;
  // 映像が流れていない回は今までどおりカードで待つ
  const f = mediaCard([fullVideo(x, y, { paused: true })], { plainButtons: true });
  const p = makePage(f.card);
  const r = p.run('apply', { now: 0 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'mode=card'); has(r.diag, 'reason=no-end'); has(r.diag, 'end=none');
  has(r.endSearch, 'why=below-min'); has(r.endSearch, 'n=');
  hasnt(p.style(), 'data-wake-hidden', '自分で押せない操作系を隠した');
  f.end.setAttribute('aria-label', 'End call');
  const s = p.run('apply', { now: 700 });
  has(s.diag, 'mode=avatar'); has(s.diag, 'end=ok');
  has(s.endSearch, 'why=matched');
  p.run('end'); eq(f.end.clicks, 1);
});
test('映像が流れていれば終了ボタンの特定を待たずにアバター表示へ進む', () => {
  const x = 250, y = 400;
  const f = mediaCard([fullVideo(x, y)], { plainButtons: true });
  const p = makePage(f.card);
  const r = p.run('apply', { now: 0 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'mode=avatar'); has(r.diag, 'end=none'); has(r.diag, 'no-end-avatar');
  // 特定できた後は印が消えて通常のアバター表示になる
  f.end.setAttribute('aria-label', 'End call');
  const s = p.run('apply', { now: 700 });
  has(s.diag, 'mode=avatar'); has(s.diag, 'end=ok');
  hasnt(s.diag, 'no-end-avatar');
  p.run('end'); eq(f.end.clicks, 1);
});
test('特定できないまま猶予を過ぎたら公式カードへ戻して固定する', () => {
  const x = 250, y = 400;
  const f = mediaCard([fullVideo(x, y)], { plainButtons: true });
  const p = makePage(f.card);
  has(p.run('apply', { now: 0 }).diag, 'mode=avatar');
  has(p.run('apply', { now: 2900 }).diag, 'mode=avatar');
  const r = p.run('apply', { now: 3100 });
  console.log('      diag: ' + r.diag);
  has(r.diag, 'mode=card'); has(r.diag, 'reason=no-end');
  // 固定した後は映像が流れていても戻らない
  has(p.run('apply', { now: 4000 }).diag, 'mode=card');
});
test('終了ボタン探索の記録は候補が無い回と一致した回を分ける', () => {
  const f = videoCard();
  const p = makePage(f.card);
  const first = p.run('apply');
  has(first.endSearch, 'why=matched'); has(first.diag, 'end=ok');
  f.speaker.remove(); f.mute.remove(); f.end.remove();
  const none = p.run('apply', { now: 700 });
  has(none.endSearch, 'n=0'); has(none.endSearch, 'why=no-cands');
});

console.log('右チャットの電話ボタンと題名');
// 2026-12-20 に実機のDOMを見た形。右の電話は aria-label="通話" の36x36で、
// 上端には「その他のオプション」の丸いアイコンも並ぶ。サイドバーの行に
// IDは無く、題名は狭い窓では見出しボタン、広い窓では aria-current の行の
// title 属性に入っている
function rightPage(o = {}) {
  const p = makePage(null, { w: 453, h: 738, ...o });
  // makePage の電話（Call、受話器SVGつき）は残し、実機と同じ並びを足す
  const options = btn('その他のオプション', R(387, 16, 27, 27));
  const back = btn('メインチャットに戻る', R(12, 14, 32, 32));
  p.header.appendChild(back); p.doc.body.appendChild(options);
  return { ...p, options, back };
}
test('右の電話だけが消え、他の丸いアイコンは残る', () => {
  const p = rightPage();
  const r = p.run('hide-phone');
  console.log('      diag: ' + r.diag);
  has(r.diag, 'phone hidden score=');
  assert(p.phone.hasAttribute('data-wake-phone-hidden'), '電話に印が無い');
  eq(p.phone.getBoundingClientRect().width, 0, '電話が見えたまま');
  assert(!p.options.hasAttribute('data-wake-phone-hidden'), 'その他のオプションまで消えた');
  assert(!p.back.hasAttribute('data-wake-phone-hidden'), '戻るまで消えた');
  assert(p.doc.getElementById('wake-phone-hide-style'), 'CSSが無い');
  // 隠れた後の監視は次点を電話に繰り上げない
  has(p.run('hide-phone').diag, 'hidden (marked)');
  assert(!p.options.hasAttribute('data-wake-phone-hidden'), '2回目で次点を消した');
  // 遷移ガードは右に入れない（読み直しも遷移も本人の自由）
  eq(p.doc.listeners.filter(l => l.type === 'click').length, 0, '右にガードが入った');
});
test('公式側が電話を作り直したら、新しい節を隠し直す', () => {
  const p = rightPage();
  p.run('hide-phone');
  const fresh = btn('通話', R(405, 12, 36, 36));
  p.phone.remove(); p.header.appendChild(fresh);
  has(p.run('hide-phone').diag, 'phone hidden score=');
  assert(fresh.hasAttribute('data-wake-phone-hidden'), '新しい電話が見えたまま');
  // 節が別の用事に使い回されたら、印を外して探し直す
  fresh.setAttribute('aria-label', 'その他のオプション');
  const again = btn('通話', R(405, 12, 36, 36));
  p.header.appendChild(again);
  p.run('hide-phone');
  assert(!fresh.hasAttribute('data-wake-phone-hidden'), '使い回された節に印が残った');
  assert(again.hasAttribute('data-wake-phone-hidden'), '本物の電話が見えたまま');
});
test('電話だと分からない回は何も隠さない（チャットは壊れない）', () => {
  const p = rightPage();
  p.phone.remove();
  // 位置と形だけの丸いアイコン。足切りを超えても、ラベルも受話器も無ければ隠さない
  const mystery = btn(null, R(405, 12, 36, 36),
    { children: [h('svg', {}, { rect: R(0, 0, 20, 20) },
        [h('path', { d: 'M4 4a8 8 0 0 1 16 0a8 8 0 0 1-16 0' }, { rect: R(0, 0, 20, 20) })])] });
  p.header.appendChild(mystery);
  const r = p.run('hide-phone');
  console.log('      diag: ' + r.diag);
  assert(!mystery.hasAttribute('data-wake-phone-hidden'), '正体不明のアイコンを消した');
  assert(!p.options.hasAttribute('data-wake-phone-hidden'));
  // ラベルが無くても受話器のSVGで分かれば隠す
  const iconOnly = btn(null, R(405, 12, 36, 36), { children: [svgPhone()] });
  mystery.remove(); p.header.appendChild(iconOnly);
  has(p.run('hide-phone').diag, 'phone hidden');
  assert(iconOnly.hasAttribute('data-wake-phone-hidden'));
});
test('電話がまだ無い読み込みの途中でも落ちない', () => {
  const p = makePage(null);
  p.phone.remove();
  has(p.run('hide-phone').diag, 'phone ');
  const late = btn('通話', R(405, 12, 36, 36));
  p.header.appendChild(late);
  has(p.run('hide-phone').diag, 'phone hidden');
});
test('左の通話開始は今までどおり電話を押せる', () => {
  const p = makePage(null);
  has(p.run('start').diag, 'phone clicked');
  eq(p.phone.clicks, 1);
  assert(!p.phone.hasAttribute('data-wake-phone-hidden'), '左の電話まで消えた');
});
test('無効な通話ボタンがあるときは別のボタンを押さない', () => {
  const p = makePage(null, { w: 936, h: 800 });
  p.phone.setAttribute('aria-label', '通話');
  p.phone.disabled = true;
  const reaction = btn('リアクションする', R(486, 5, 27, 27), {
    children: [h('svg', {}, { rect: R(0, 0, 20, 20) },
      [h('path', { d: 'M22 16.92v3a2 2 0 0 1-2.18 2' }, { rect: R(0, 0, 20, 20) })])]
  });
  p.header.appendChild(reaction);
  const r = p.run('start');
  has(r.diag, 'phone disabled');
  eq(p.phone.clicks, 0, '無効な通話を押した');
  eq(reaction.clicks, 0, 'リアクションするを押した');
  eq(p.run('probe').phone, true, '無効な通話を電話なしと見た');
  p.phone.disabled = false;
  has(p.run('start').diag, 'phone clicked');
  eq(p.phone.clicks, 1, '有効になった通話を押していない');
  eq(reaction.clicks, 0, '有効化のあと別ボタンを押した');
});
test('通話ラベルが無いときは従来の点数で選ぶ', () => {
  const p = makePage(null);
  p.phone.remove();
  const icon = btn(null, R(380, 10, 36, 36), { children: [svgPhone()] });
  p.header.appendChild(icon);
  has(p.run('start').diag, 'phone clicked');
  eq(icon.clicks, 1);
});

function titlePage(o = {}) {
  const win = { innerWidth: o.w ?? 907, innerHeight: 644 };
  const doc = new Document(win);
  doc.title = o.docTitle ?? 'チャット — Muse';
  const title = o.title ?? 'wake-muse 通話・操作テスト';
  if (o.switcher !== false) {
    // 実機の形。題名の後ろに「未読のチャット」などが続くので、
    // ボタン全体の文字を名前として採ってはいけない
    const span = h('span', { class: 'flex min-w-0 flex-col', title },
      { rect: R(164, 19, 196, 22) },
      [h('span', { class: 'block min-w-0 truncate' }, { rect: R(164, 19, 196, 22), text: title })]);
    doc.body.appendChild(h('button',
      { type: 'button', 'data-testid': 'hatch-chat-switcher-trigger' },
      { rect: R(124, 12, 250, 36) },
      [h('span', { class: 'relative flex' }, { rect: R(136, 20, 20, 20) }), span,
       h('span', { class: 'sr-only' }, { text: '未読のチャット' }),
       h('span', { class: 'sr-only' }, { text: 'チャットとサイドチャットを開く' })]));
  }
  if (o.rows) {
    for (const [name, current] of o.rows) {
      const attrs = { 'data-testid': 'hatch-thread-row', role: 'button', tabindex: '0' };
      if (current) attrs['aria-current'] = 'page';
      doc.body.appendChild(h('div', attrs, { rect: R(80, 100, 232, 36) },
        [h('div', { class: 'min-w-0 flex-1 px-1' }, {},
          [h('p', { class: 'truncate' }, {},
            [h('span', { class: 'min-w-0 flex-1 truncate', title: name }, { text: name })])])]));
    }
  }
  const location = { href: o.href ?? 'https://muse.ai/thread/abc123',
    origin: 'https://muse.ai', pathname: '/thread/abc123', search: '' };
  const fn = new Function('P', 'D', 'document', 'location', 'URL', TITLE_JS);
  return (chatId = 'abc123', defs = DEFS) =>
    JSON.parse(fn({ chatId }, defs, doc, location, URL));
}
test('940幅: 見出しの title 属性が題名で、未読の文字は混ざらない', () => {
  const out = titlePage()();
  eq(out[0], 'wake-muse 通話・操作テスト', '最初の候補');
  assert(!out.some(c => c.includes('未読')), 'ボタン全体の文字を候補に入れた: ' + JSON.stringify(out));
});
test('広い窓: 見出しが無くても aria-current の行から取れる', () => {
  const out = titlePage({ switcher: false, w: 1247,
    rows: [['別のチャット', false], ['wake-muse 通話・操作テスト', true], ['もう1つ', false]] })();
  eq(out[0], 'wake-muse 通話・操作テスト', '最初の候補');
  assert(!out.includes('別のチャット'), '別の行の名前が混ざった');
});
test('別の画面にいる回は名前を取らない（一覧の行にIDが無い）', () => {
  const run = titlePage({ rows: [['wake-muse 通話・操作テスト', true]] });
  eq(JSON.stringify(run('other-id')), '[]', '別のIDで今の名前を返した');
  const home = titlePage({ href: 'https://muse.ai/',
    rows: [['wake-muse 通話・操作テスト', true]] });
  eq(JSON.stringify(home()), '[]', 'ホームで名前を返した');
});
test('今いる行が複数ある作りでは、その経路を採らない', () => {
  const out = titlePage({ switcher: false,
    rows: [['1つ目', true], ['2つ目', true]] })();
  assert(!out.includes('1つ目') && !out.includes('2つ目'), JSON.stringify(out));
  eq(out[out.length - 1], 'チャット — Muse', '最後はページ題名');
});
test('旧版の定義キャッシュ（新しい鍵が無い）でも題名が取れる', () => {
  const defs = JSON.parse(JSON.stringify(DEFS));
  delete defs.selectors.chatSwitcher; delete defs.selectors.currentThreadRow;
  eq(titlePage()('abc123', defs)[0], 'wake-muse 通話・操作テスト');
  eq(titlePage()('abc123', {})[0], 'wake-muse 通話・操作テスト');
});



console.log('覆いの下での確定（2026-12-22 一瞬の公式画面）');
test('不変条件: アバター形は終了ボタンの特定と presentedOk を含む', () => {
  const f = videoCard(); const p = makePage(f.card);
  const r = p.run('apply');
  eq(r.presented, 'avatar');
  eq(r.presentedOk, true);
  has(r.diag, 'end=ok');
  has(r.diag, 'mode=avatar');
});
test('アバターの形は、操作系が見えていないことまで確かめてから返す', () => {
  const f = videoCard(); const p = makePage(f.card);
  const r = p.run('apply');
  eq(r.presented, 'avatar', '形');
  eq(r.presentedOk, true, '形の確認が通っていない: ' + r.diag);
});
test('映像が流れていれば、終了ボタンが特定できない間もアバターの形が覆いを外す根拠になる', () => {
  const x = 250, y = 400;
  const f = mediaCard([fullVideo(x, y)], { plainButtons: true });
  const p = makePage(f.card);
  const r = p.run('apply', { now: 0 });
  // 2026-12-23 の仕様変更。接続の証拠は終了ボタンの特定から
  // 「映像が流れていること」へ移した。形の確認（操作系が見えて
  // いないこと）は今までどおり presentedOk が見る
  eq(r.presented, 'avatar', '形');
  eq(r.presentedOk, true, '形の確認が通っていない: ' + r.diag);
  f.end.setAttribute('aria-label', 'End call');
  const s = p.run('apply', { now: 150 });
  eq(s.presented, 'avatar', '特定できてもアバターのまま');
  eq(s.presentedOk, true, '進んだ姿の確認');
});
test('覆いの猶予を過ぎたら、印を全部外してカード表示で確定する', () => {
  const f = videoCard(); const p = makePage(f.card);
  has(p.run('apply').diag, 'mode=avatar');
  const r = p.run('apply-card');
  console.log('      diag: ' + r.diag);
  eq(r.presented, 'card', '形');
  eq(r.presentedOk, true, 'カードの姿の確認');
  has(r.diag, 'cover-timeout');
  for (const a of ['data-wake-avatar', 'data-wake-keep', 'data-wake-hidden'])
    eq(p.doc.querySelectorAll('[' + a + ']').length, 0, a + ' が残っている');
  // 公式の操作系が戻っているので、本人がそのまま切れる
  assert(f.end.getBoundingClientRect().width > 0, '終了ボタンが見えたままになっていない');
  p.run('end'); eq(f.end.clicks, 1, 'カード確定の後も終了が押せる');
});
test('操作系が隠れ切らなかった姿は、アバターの形として通さない', () => {
  const f = videoCard(); const p = makePage(f.card);
  p.run('apply');
  // 公式側がピルを作り直して、印の無い節が入った姿。次の apply で
  // 隠し直すのが本道だが、確認そのものは今の姿で落ちること
  const stray = btn('Speaker', R(300, 620, 36, 36));
  f.card.appendChild(stray);
  const r = p.run('summary');
  eq(r.presented, 'avatar', '形');
  eq(r.presentedOk, false, '見えている操作系があるのに通した');
  // 要約は媒体とUIのラベルまでで、チャット本文は入らない
  has(r.summary, 'video=['); has(r.summary, 'labels=[');
  hasnt(r.summary, 'チャット本文', '本文が要約へ出た');
  eq(p.run('apply').presentedOk, true, '次のapplyで隠し直して通る');
});
test('覆いの重なりは、背景とカードの両方より上にある', () => {
  // 前は覆いが背景より下にあって、カードが出た最初の apply で公式
  // カードが覆いの上にそのまま現れていた。数字の大小そのものを守る
  const main = readFileSync(join(root, 'src/WakeMuse/Features/PageCover.cs'), 'utf8');
  const cover = Number(main.match(/wake-cover[\s\S]*?z-index:(\d+)/)[1]);
  const zs = [...cs.matchAll(/z-index:(\d+)/g)].map(m => Number(m[1]));
  assert(zs.length >= 2, 'カード側の重なりが読めない');
  assert(cover > Math.max(...zs),
    `覆い ${cover} がカード側 ${Math.max(...zs)} より下にある`);
});
test('apply のポーリングでは要約を組まない', () => {
  const f = videoCard(); const p = makePage(f.card);
  eq(p.run('apply').summary, '', 'applyで要約を組んでいる');
  assert(p.run('summary').summary.length > 0, 'summaryで取れない');
});

console.log('メディアの終了検出');
test('track=ended でも要素が再生中の顔なら mediaLive は false', () => {
  // 2026-12-22 09:58 実機: end を押した2秒後に track=ended になった
  // のに、要素は paused=no / readyState=4 のままで、再生中判定が
  // true を返し続けて終了が永遠に検出できなかった
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1, srcObject: streamOf() });
  const p = makePage(f.card);
  eq(p.run('apply').mediaLive, true, 'live の間は true でない');
  f.video.srcObject = streamOf({ readyState: 'ended' });
  eq(p.run('apply').mediaLive, false, 'track=ended を再生中が上書きした');
  eq(p.run('state').mediaLive, false, 'state でも false でない');
});
test('同居する別の video が再生中でも、アバターが終われば mediaLive は false', () => {
  // 実機では隠れた 180x309 の video が通話終了後も動き続けていた
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1, srcObject: streamOf() });
  const p = makePage(f.card);
  p.run('apply');
  const other = h('video', {}, { rect: R(f.x, f.y, 180, 309), readyState: 4,
    videoWidth: 360, paused: false, currentTime: 1, __sample: BLACK });
  f.card.appendChild(other);
  f.video.srcObject = streamOf({ readyState: 'ended' });
  eq(p.run('apply').mediaLive, false, '同居 video の再生に引きずられた');
});
test('トラックが無い video は再生中判定で見る', () => {
  const f = videoCard();
  Object.assign(f.video, { paused: false, currentTime: 1 });
  const p = makePage(f.card);
  eq(p.run('state').mediaLive, true, '再生中なのに live でない');
  f.video.paused = true;
  // apply は止まったアバターの再生を試みるので、state で見る
  eq(p.run('state').mediaLive, false, '止まっているのに live のまま');
});

console.log(`\n${pass} 件通過、${fail} 件失敗`);
process.exit(fail ? 1 : 0);
