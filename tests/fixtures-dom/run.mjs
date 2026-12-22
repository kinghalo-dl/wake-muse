// 実機DOM素材（このフォルダの *.json）に、本物の探索JSをそのまま当てる。
// 形と約束は README.md。素材が1つも無ければその旨を出して正常終了する
// ので、実機素材が届く前でもテストの一巡へ入れておいてよい。
//
//   node tests/fixtures-dom/run.mjs
//
// expect がある素材は期待どおりかを厳しく見て、無い素材は安全側だけ
// 見る（タスク系を押していない、押したボタンは高々1つ）。印を付け
// 切れていない実機素材も、そのまま置けば回る形にしてある。
import { readFileSync, readdirSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { El, Document, computedStyle } from '../call-script/dom.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const voiceCs = readFileSync(join(root, 'src/WakeMuse/Features/Composer.cs'), 'utf8');
const VOICE_JS = voiceCs.match(/const string VoiceJs = """\n([\s\S]*?)\n\s*""";/)[1];
const callCs = readFileSync(join(root, 'src/WakeMuse/Services/CallScript.cs'), 'utf8');
const CALL_JS = callCs.match(/internal const string Js = """\n([\s\S]*?)\n\s*""";/)[1];
const DEFS = JSON.parse(readFileSync(join(root, 'definitions/ui-definitions.json'), 'utf8'));
// 候補に入れてはいけない相手。JS 側の RE.task と同じ顔ぶれを、
// テスト側でも独立に持つ（JS 側が緩んだら、ここで捕まる）
const TASK = /(タスク|\btask\b|scheduled|スケジュール|ジョブ|composer-stop|生成.{0,3}停止|回答.{0,3}停止|応答.{0,3}停止|stop generating|stop (the )?(response|answer|task|generation))/i;
const labelOf = el => [el.getAttribute('aria-label') || '', el.getAttribute('title') || '',
  el.getAttribute('data-testid') || '', el.getAttribute('data-test-id') || '',
  el.id || ''].join(' ');

function build(node, refs) {
  const attrs = { ...(node.attrs || {}) };
  const opts = {
    rect: node.rect || { left: 0, top: 0, width: 0, height: 0 },
    css: node.css || {}, text: node.text || '',
    disabled: !!(node.disabled || 'disabled' in attrs),
  };
  for (const k of ['readyState','videoWidth','videoHeight','complete','naturalWidth',
                   'naturalHeight','width','height','paused','ended','currentTime','__sample'])
    if (k in node) opts[k] = node[k];
  const el = new El(node.tag, attrs, opts, (node.children || []).map(c => build(c, refs)));
  if ('value' in node) el.value = node.value;
  if (attrs.contenteditable !== undefined) el.isContentEditable = attrs.contenteditable !== 'false';
  if (node.ref) refs.set(node.ref, el);
  el.__ref = node.ref || '';
  return el;
}

// 動作ごとにDOMを作り直す。stop で押した節が cancel の判定に混ざらない
function page(fix) {
  const win = { innerWidth: fix.window?.innerWidth ?? 940,
    innerHeight: fix.window?.innerHeight ?? 700 };
  const doc = new Document(win);
  const refs = new Map();
  doc.body.appendChild(build(fix.root, refs));
  const href = fix.url || 'https://muse.ai/thread/masked';
  const location = { href, origin: 'https://muse.ai',
    pathname: '/thread/masked', search: '' };
  const buttons = () => [...doc.querySelectorAll('button, [role="button"]')];
  return { doc, win, refs, location, buttons,
    clicked: () => buttons().filter(b => b.clicks > 0) };
}
function runVoice(fix, action) {
  const p = page(fix);
  const fn = new Function('ACTION', 'document', 'location', 'getComputedStyle',
    'innerWidth', 'innerHeight', VOICE_JS);
  const r = JSON.parse(fn(action, p.doc, p.location, computedStyle,
    p.win.innerWidth, p.win.innerHeight));
  return { ...p, r };
}
function runCall(fix, action) {
  const p = page(fix);
  const fn = new Function('ACTION', 'P', 'D', 'document', 'window', 'location',
    'getComputedStyle', 'innerWidth', 'innerHeight', 'URL', CALL_JS);
  const run = a => JSON.parse(fn(a, { zoom: 1, muted: false, guard: true, chatId: 'masked' },
    DEFS, p.doc, p.win, p.location, computedStyle, p.win.innerWidth, p.win.innerHeight, URL));
  return { ...p, r: run(action), run };
}

let pass = 0, fail = 0;
function test(name, fn) {
  try { fn(); pass++; console.log('  ok  ' + name); }
  catch (e) { fail++; console.log('  NG  ' + name + '\n      ' + e.message); }
}
const assert = (c, m) => { if (!c) throw new Error(m || 'assert'); };

const files = existsSync(here) ? readdirSync(here).filter(f => f.endsWith('.json')).sort() : [];
if (!files.length) {
  console.log('素材がまだ無い（tests/fixtures-dom/*.json）。形は README.md。');
  process.exit(0);
}

for (const file of files) {
  const fix = JSON.parse(readFileSync(join(here, file), 'utf8'));
  const name = `${fix.name || file}（${fix.source || 'real'}）`;
  const ex = fix.expect || null;
  if ((fix.script || 'voice') === 'call') {
    test(`${name}: 通話カードの姿`, () => {
      const { r, refs, clicked } = runCall(fix, 'apply');
      if (ex) {
        if ('card' in ex) assert(r.card === ex.card, `card 期待=${ex.card} 実際=${r.card} ${r.diag}`);
        if (ex.mode) assert(r.presented === ex.mode, `mode 期待=${ex.mode} 実際=${r.presented} ${r.diag}`);
        if ('presentedOk' in ex)
          assert(r.presentedOk === ex.presentedOk, `presentedOk=${r.presentedOk} ${r.diag}`);
        for (const ref of ex.mustNotClick || [])
          assert(!refs.get(ref)?.clicks, `${ref} を押した`);
      }
      assert(clicked().length === 0, 'apply でボタンを押した');
      if (ex?.end) {
        // 同じDOMで apply の後に切れることまで見る。隠した公式ボタンが
        // 押せなければ、アバターだけの表示は成立しない
        const e = runCall(fix, 'apply');
        assert(e.refs.get(ex.end), `end の ref ${ex.end} が無い`);
        e.run('end');
        assert(e.refs.get(ex.end).clicks === 1, '終了を押せていない');
      }
    });
    continue;
  }
  test(`${name}: 状態`, () => {
    const { r } = runVoice(fix, 'state');
    if (!ex) return;
    for (const k of ['pill', 'hasComposer', 'recording', 'busy'])
      if (k in ex) assert(r[k] === ex[k],
        `${k} 期待=${ex[k]} 実際=${r[k]}（要約は summary で取る）`);
  });
  for (const action of ['stop', 'cancel', 'start', 'send']) {
    // 期待が無い素材は、録音の停止と取り消しだけ安全側を見る
    if (!ex && action !== 'stop' && action !== 'cancel') continue;
    if (ex && !(action in ex) && action !== 'stop' && action !== 'cancel') continue;
    test(`${name}: ${action}`, () => {
      const { r, refs, clicked } = runVoice(fix, action);
      const hit = clicked();
      for (const b of hit)
        assert(!TASK.test(labelOf(b)),
          `タスク系を押した: ${labelOf(b)}（${r.reason} ${r.summary || ''}）`);
      assert(hit.length <= 1, `ボタンを${hit.length}個押した`);
      for (const ref of ex?.mustNotClick || [])
        assert(!refs.get(ref)?.clicks, `${ref} を押した（${r.reason}）`);
      if (!ex || !(action in ex)) return;
      const want = ex[action];
      if (want === null) {
        assert(hit.length === 0,
          `何も押してはいけない姿で ${hit.map(b => b.__ref || labelOf(b)).join(',')} を押した`);
        return;
      }
      const el = refs.get(want);
      assert(el, `ref ${want} が素材に無い`);
      assert(el.clicks === 1,
        `${want} を押せていない: ${r.reason} ${r.summary || ''}`);
    });
  }
}

console.log(`\n素材${files.length}点 ${pass} 件通過、${fail} 件失敗`);
process.exit(fail ? 1 : 0);
