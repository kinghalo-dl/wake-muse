// Features/Composer.cs の VoiceJs の机上検証。
//
//   node tests/voice-script/run.mjs
//
// 肝は録音中の姿だ。録音が始まると muse.ai の入力欄はDOMから消えて、
// 破棄・経過時間・停止・送信のピルに置き換わる。入力欄の近傍を候補に
// する前提がそこで崩れて、2026-12-22の実機では停止を押したつもりの
// まま録音が2分半続いた。ここでは入力欄の無い録音画面を模して、
// 経過時間の入れ物の中の正しいボタンが押されることを確かめる。
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { El, Document, computedStyle } from '../call-script/dom.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const cs = readFileSync(join(root, 'src/WakeMuse/Features/Composer.cs'), 'utf8');
const m = cs.match(/const string VoiceJs = """\n([\s\S]*?)\n\s*""";/);
if (!m) { console.error('VoiceJs を取り出せません'); process.exit(2); }
const JS = m[1];

const h = (tag, attrs = {}, opts = {}, children = []) => new El(tag, attrs, opts, children);
const R = (left, top, width, height) => ({ left, top, width, height });
const svg = (...paths) => h('svg', {}, { rect: R(0, 0, 20, 20) },
  paths.map(d => h('path', { d }, { rect: R(0, 0, 20, 20) })));
const trashSvg = () => svg('M3 6h18', 'M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6', 'M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2');
const arrowSvg = () => svg('M12 19V5', 'm5 12 7-7 7 7');
const squareSvg = () => h('svg', {}, { rect: R(0, 0, 20, 20) },
  [h('rect', { x: '6', y: '6', width: '12', height: '12', rx: '2' }, { rect: R(0, 0, 20, 20) })]);
const btn = (label, rect, icon) =>
  h('button', label ? { 'aria-label': label } : {}, { rect }, icon ? [icon] : []);

// 録音中の画面。入力欄は無く、下部に破棄・0:21・停止・送信のピルがある。
// 周りには、入力欄が無いときに候補へ混ざりうる「停止」っぽい別物を置く。
function recordingPage(o = {}) {
  const win = { innerWidth: 940, innerHeight: 700 };
  const doc = new Document(win);
  const trash = btn(o.labels ? '録音を破棄' : '', R(118, 600, 36, 36), trashSvg());
  const timer = h('span', {}, { rect: R(170, 608, 40, 20), text: '0:21' });
  const stop = btn(o.labels ? '停止' : '', R(468, 600, 36, 36), o.bareStop ? null : squareSvg());
  const send = btn(o.labels ? '送信' : '', R(512, 600, 36, 36), arrowSvg());
  const pill = h('div', {}, { rect: R(90, 590, 480, 56) }, [trash, timer, stop, send]);
  // 画面の他の場所にある別物。生成の停止、チェック印、閉じる
  const decoyStop = btn('生成を停止', R(400, 520, 36, 36), squareSvg());
  const decoyCheck = btn('', R(760, 560, 36, 36), svg('M20 6 9 17l-5-5'));
  const decoyClose = btn('閉じる', R(880, 20, 36, 36), svg('M18 6 6 18', 'M6 6l12 12'));
  const main = h('div', {}, { rect: R(0, 0, 940, 700) },
    [h('div', {}, { rect: R(0, 60, 600, 500), text: 'チャット本文' }),
     h('span', {}, { rect: R(520, 500, 36, 18), text: '1:10' }),
     decoyStop, decoyCheck, decoyClose, h('div', {}, { rect: R(80, 580, 520, 80) }, [pill])]);
  doc.body.appendChild(main);
  const location = { href: 'https://muse.ai/thread/abc123' };
  const fn = new Function('ACTION', 'document', 'location', 'getComputedStyle',
    'innerWidth', 'innerHeight', JS);
  const run = a => JSON.parse(fn(a, doc, location, computedStyle, 940, 700));
  return { run, trash, stop, send, decoyStop, decoyCheck, decoyClose };
}

let pass = 0, fail = 0;
function test(name, fn) {
  try { fn(); pass++; console.log('  ok  ' + name); }
  catch (e) { fail++; console.log('  NG  ' + name + '\n      ' + e.message); }
}
const assert = (c, msg) => { if (!c) throw new Error(msg || 'assert'); };

test('録音中の停止はピルの中の停止を押す（ラベルあり）', () => {
  const p = recordingPage({ labels: true });
  const r = p.run('stop');
  assert(r.ok && p.stop.clicks === 1, JSON.stringify(r).slice(0, 400));
  assert(!p.decoyStop.clicks && !p.send.clicks && !p.trash.clicks, '別物を押した');
});
test('録音中の停止はラベルが無くても四角で当てる', () => {
  const p = recordingPage();
  const r = p.run('stop');
  assert(r.ok && p.stop.clicks === 1, JSON.stringify(r).slice(0, 400));
  assert(!p.decoyStop.clicks && !p.decoyCheck.clicks, '別物を押した');
});
test('停止に形もラベルも無ければ消去法で残りを押す', () => {
  const p = recordingPage({ bareStop: true });
  const r = p.run('stop');
  assert(r.ok && p.stop.clicks === 1, JSON.stringify(r).slice(0, 400));
});
test('録音中の取り消しはごみ箱を押す', () => {
  const p = recordingPage();
  const r = p.run('cancel');
  assert(r.ok && p.trash.clicks === 1, JSON.stringify(r).slice(0, 400));
  assert(!p.decoyClose.clicks && !p.stop.clicks, '別物を押した');
});
test('録音中は入力欄が無くても recording と分かる', () => {
  const p = recordingPage();
  const r = p.run('state');
  assert(r.recording === true, JSON.stringify(r).slice(0, 300));
});
test('ピルが無ければ録音中にならない', () => {
  const win = { innerWidth: 940, innerHeight: 700 };
  const doc = new Document(win);
  doc.body.appendChild(h('div', {}, { rect: R(0, 0, 940, 700) },
    [h('span', {}, { rect: R(100, 100, 40, 20), text: '0:58' })]));
  const fn = new Function('ACTION', 'document', 'location', 'getComputedStyle',
    'innerWidth', 'innerHeight', JS);
  const r = JSON.parse(fn('state', doc, { href: 'https://muse.ai/' }, computedStyle, 940, 700));
  assert(r.recording === false, JSON.stringify(r).slice(0, 300));
});

test('ピルが無い回は生成の停止を押さない', () => {
  const win = { innerWidth: 940, innerHeight: 700 };
  const doc = new Document(win);
  const gen = h('button', { 'aria-label': '停止', 'data-testid': 'hatch-composer-stop-button' },
    { rect: R(486, 583, 32, 32) }, [squareSvg()]);
  const box = h('div', {}, { rect: R(80, 560, 560, 80) },
    [h('textarea', {}, { rect: R(100, 570, 360, 50) }), gen]);
  doc.body.appendChild(h('div', {}, { rect: R(0, 0, 940, 700) }, [box]));
  const fn = new Function('ACTION', 'document', 'location', 'getComputedStyle',
    'innerWidth', 'innerHeight', JS);
  const r = JSON.parse(fn('stop', doc, { href: 'https://muse.ai/' }, computedStyle, 940, 700));
  assert(!gen.clicks, '生成の停止を押した: ' + JSON.stringify(r).slice(0, 300));
  const st = JSON.parse(fn('state', doc, { href: 'https://muse.ai/' }, computedStyle, 940, 700));
  assert(st.pill === false && st.hasComposer === true, JSON.stringify(st).slice(0, 300));
});


// ── 2026-12-22「停止を拾えず録音が残る回」の形 ──
// 前の門で落ちていたピルの姿を1つずつ置く。候補はピルの中だけで、
// タスク系は候補に入らない、という決まりはどの形でも同じに確かめる
const checkSvg = () => svg('M20 6 9 17l-5-5');
const crossSvg = () => svg('M18 6 6 18', 'M6 6l12 12');
function pageOf(rootChildren, w = 940, hh = 700) {
  const doc = new Document({ innerWidth: w, innerHeight: hh });
  doc.body.appendChild(h('div', {}, { rect: R(0, 0, w, hh) }, rootChildren));
  const fn = new Function('ACTION', 'document', 'location', 'getComputedStyle',
    'innerWidth', 'innerHeight', JS);
  const run = a => JSON.parse(fn(a, doc, { href: 'https://muse.ai/thread/masked' },
    computedStyle, w, hh));
  return { doc, run };
}
const taskStop = (x, y) => h('button',
  { 'aria-label': '停止', 'data-testid': 'hatch-composer-stop-button' },
  { rect: R(x, y, 36, 36) }, [squareSvg()]);

test('広い窓で真ん中にいるピル（幅820・深い入れ子・割れた時刻）', () => {
  // 新しいチャットで入力欄が真ん中、ピルは入力欄の最大幅まで拡がり、
  // 時刻は span に割れて9段の入れ子の中。前の門は幅・位置・書式・
  // 深さのどれでも落ちていた
  const trash = btn('録音を破棄', R(260, 360, 36, 36), trashSvg());
  let timer = h('span', {}, { rect: R(320, 368, 44, 20) },
    [h('span', {}, { rect: R(320, 368, 12, 20), text: '1' }),
     h('span', {}, { rect: R(332, 368, 6, 20), text: ':' }),
     h('span', {}, { rect: R(338, 368, 24, 20), text: '05' })]);
  for (let i = 0; i < 9; i++)
    timer = h('div', {}, { rect: R(316 - i, 364, 56 + i * 2, 28) }, [timer]);
  const stop = btn('停止', R(980, 360, 36, 36), squareSvg());
  const send = btn('送信', R(1024, 360, 36, 36), arrowSvg());
  const pill = h('div', {}, { rect: R(230, 348, 820, 64) }, [trash, timer, stop, send]);
  const p = pageOf([h('span', {}, { rect: R(600, 200, 36, 18), text: '1:10' }), pill], 1280, 800);
  const r = p.run('stop');
  assert(r.ok && stop.clicks === 1, JSON.stringify(r).slice(0, 500));
  assert(!trash.clicks && !send.clicks, '別物を押した');
});

test('×と✓だけのピル（送信もごみ箱も無い）', () => {
  const cancel = btn('', R(150, 600, 36, 36), crossSvg());
  const timer = h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' });
  const stop = btn('', R(480, 600, 36, 36), checkSvg());
  const p = pageOf([h('div', {}, { rect: R(120, 590, 440, 56) }, [cancel, timer, stop])]);
  assert(p.run('state').pill === true, 'ピルと認めていない');
  const r = p.run('stop');
  assert(r.ok && stop.clicks === 1 && !cancel.clicks, JSON.stringify(r).slice(0, 400));
  const q = pageOf([h('div', {}, { rect: R(120, 590, 440, 56) },
    [btn('', R(150, 600, 36, 36), crossSvg()),
     h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' }),
     btn('', R(480, 600, 36, 36), checkSvg())])]);
  assert(q.run('cancel').ok, '取り消しが拾えない');
});

test('時刻の書式が変わっても拾う（1時間・小数・録音中・全角・分秒）', () => {
  for (const t of ['0:21', '1:00:05', '0:05.3', '録音中 0:05', '０：２１', '1分05秒', '● 0:05', '12:34']) {
    const stop = btn('停止', R(480, 600, 36, 36), squareSvg());
    const p = pageOf([h('div', {}, { rect: R(120, 590, 460, 56) },
      [btn('録音を破棄', R(150, 600, 36, 36), trashSvg()),
       h('span', {}, { rect: R(210, 608, 70, 20), text: t }), stop,
       btn('送信', R(524, 600, 36, 36), arrowSvg())])]);
    const r = p.run('stop');
    assert(r.ok && stop.clicks === 1, `時刻「${t}」で落ちた: ${r.summary || ''}`);
  }
});

test('生成中と録音中が重なっても、タスクの停止は押さない', () => {
  // 生成の停止がピルの外側の入れ物にいる形。前の作りは外側まで
  // 遡った入れ物を採用してからタスク系の混入で落とす余地があった
  const trash = btn('録音を破棄', R(150, 600, 36, 36), trashSvg());
  const stop = btn('停止', R(480, 600, 36, 36), squareSvg());
  const send = btn('送信', R(524, 600, 36, 36), arrowSvg());
  const gen = taskStop(600, 600);
  const pill = h('div', {}, { rect: R(120, 590, 460, 56) },
    [trash, h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' }), stop, send]);
  const p = pageOf([h('div', {}, { rect: R(100, 580, 580, 80) }, [pill, gen])]);
  const r = p.run('stop');
  assert(r.ok && stop.clicks === 1, JSON.stringify(r).slice(0, 400));
  assert(!gen.clicks, '生成の停止を押した');
});

test('生成の停止がピルと同じ列にいても、録音は止められる', () => {
  // 入れ物ごと落とす決まりだと、この形では録音を止める口が無くなる。
  // タスク系は候補から外した上で、残りから停止を選ぶ
  const gen = h('button', { 'aria-label': 'タスクを停止' }, { rect: R(570, 600, 36, 36) }, [squareSvg()]);
  const stop = btn('録音を停止', R(480, 600, 36, 36), squareSvg());
  const p = pageOf([h('div', {}, { rect: R(120, 590, 520, 56) },
    [btn('録音を破棄', R(150, 600, 36, 36), trashSvg()),
     h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' }), stop,
     btn('送信', R(524, 600, 36, 36), arrowSvg()), gen])]);
  const r = p.run('stop');
  assert(r.ok && stop.clicks === 1 && !gen.clicks, JSON.stringify(r).slice(0, 400));
});

test('生成中だけの画面では何も押さず、要約が返る', () => {
  const gen = taskStop(520, 600);
  const secret = h('button', { 'aria-label': 'コピー' }, { rect: R(300, 540, 32, 32),
    text: 'これはチャット本文の秘密の続きでログへ出してはいけない' });
  const p = pageOf([
    h('span', {}, { rect: R(520, 500, 36, 18), text: '1:10' }), secret,
    h('div', {}, { rect: R(100, 580, 500, 70) },
      [h('textarea', {}, { rect: R(120, 590, 360, 50) }), gen])]);
  const r = p.run('stop');
  assert(!r.ok && !gen.clicks && !secret.clicks, '別物を押した: ' + JSON.stringify(r).slice(0, 300));
  assert(r.summary.includes('pill=0') && r.summary.includes('composer=1')
    && r.summary.includes('hatch-composer-stop-button'), '要約が薄い: ' + r.summary);
  assert(!r.summary.includes('秘密') && !r.diag.includes('秘密'), 'チャット本文がログへ出た');
  // ポーリングでは要約を組まない
  eq2(p.run('state').summary, '', 'stateで要約を組んでいる');
  assert(p.run('summary').summary.length > 0, 'summaryで取れない');
});
function eq2(a, b, m) { if (a !== b) throw new Error(`${m} 期待=${JSON.stringify(b)} 実際=${JSON.stringify(a)}`); }

test('文字だけのキャンセル／確定のダイアログはピルにしない', () => {
  const cancel = h('button', {}, { rect: R(300, 600, 96, 36), text: 'キャンセル' });
  const ok = h('button', {}, { rect: R(420, 600, 96, 36), text: '確定' });
  // ラベルにも同じ言葉が入る作りでも、アイコンも送信も波形も無ければ通さない
  cancel.setAttribute('aria-label', 'キャンセル'); ok.setAttribute('aria-label', '確定');
  const p = pageOf([h('div', {}, { rect: R(200, 560, 420, 90) },
    [h('span', {}, { rect: R(240, 608, 40, 20), text: '1:10' }), cancel, ok])]);
  assert(p.run('state').pill === false, 'ダイアログをピルと認めた');
  assert(!p.run('stop').ok && !ok.clicks && !cancel.clicks, 'ダイアログのボタンを押した');
});

test('一時停止と停止が並ぶピルでは停止を押す', () => {
  const pause = btn('一時停止', R(430, 600, 36, 36), squareSvg());
  const stop = btn('停止', R(480, 600, 36, 36), squareSvg());
  const p = pageOf([h('div', {}, { rect: R(120, 590, 460, 56) },
    [btn('録音を破棄', R(150, 600, 36, 36), trashSvg()),
     h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' }), pause, stop,
     btn('送信', R(524, 600, 36, 36), arrowSvg())])]);
  const r = p.run('stop');
  assert(r.ok && stop.clicks === 1 && !pause.clicks, JSON.stringify(r).slice(0, 400));
});

test('破棄のアイコンが変わっても、取り消しは消去法で拾う', () => {
  const bare = btn('', R(150, 600, 36, 36), null);
  const p = pageOf([h('div', {}, { rect: R(120, 590, 460, 56) },
    [bare, h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' }),
     btn('停止', R(480, 600, 36, 36), squareSvg()),
     btn('送信', R(524, 600, 36, 36), arrowSvg())])]);
  const r = p.run('cancel');
  assert(r.ok && bare.clicks === 1, JSON.stringify(r).slice(0, 400));
});

test('覚え書きのピルに生成の停止が後から現れても、候補に入らない', () => {
  const stop = btn('停止', R(480, 600, 36, 36), squareSvg());
  const pill = h('div', {}, { rect: R(120, 590, 520, 56) },
    [btn('録音を破棄', R(150, 600, 36, 36), trashSvg()),
     h('span', {}, { rect: R(210, 608, 40, 20), text: '0:21' }), stop,
     btn('送信', R(524, 600, 36, 36), arrowSvg())]);
  const p = pageOf([pill]);
  assert(p.run('state').pill === true, '最初の特定で落ちた');
  const gen = taskStop(570, 600);
  pill.appendChild(gen);   // 生成が始まって、同じ入れ物へ停止が入った
  const r = p.run('stop');
  assert(r.ok && stop.clicks === 1 && !gen.clicks, JSON.stringify(r).slice(0, 400));
});

// 書きかけへの追記と、取り消しでの復元。公式側の画面の入れ替わりは
// テストが演じて、押す分と書き戻す分は本物のJSを通す
const injectCs = readFileSync(join(root, 'src/WakeMuse/Features/Composer.cs'), 'utf8');
const setText = injectCs.match(/const string SetTextJs = """\n([\s\S]*?)\n\s*""";/)[1];
test('書きかけへ追記され、取り消しで書きかけだけに戻る', () => {
  const doc = new Document({ innerWidth: 940, innerHeight: 700 });
  const stage = h('div', {}, { rect: R(0, 0, 940, 700) });
  doc.body.appendChild(stage);
  const fn = new Function('ACTION', 'document', 'location', 'getComputedStyle',
    'innerWidth', 'innerHeight', JS);
  const run = a => JSON.parse(fn(a, doc, { href: 'https://muse.ai/thread/masked' },
    computedStyle, 940, 700));
  let composerEl;
  const showComposer = text => {
    stage.textContent = '';
    composerEl = h('div', { contenteditable: 'true', 'aria-label': 'メッセージ' },
      { rect: R(120, 590, 420, 50), text });
    composerEl.isContentEditable = true;
    const mic = btn('音声入力', R(560, 600, 36, 36));
    stage.appendChild(h('div', {}, { rect: R(100, 580, 520, 70) }, [composerEl, mic]));
    return mic;
  };
  const before = '書きかけの文';
  const mic = showComposer(before);
  const started = run('start');
  assert(started.ok && mic.clicks === 1, 'マイクを押せていない: ' + JSON.stringify(started).slice(0, 300));
  eq2(started.text, before, '録音前の文字列を控えていない');
  // 公式側は入力欄を消してピルへ置き換える
  stage.textContent = '';
  const stop = btn('停止', R(480, 600, 36, 36), squareSvg());
  stage.appendChild(h('div', {}, { rect: R(120, 590, 460, 56) },
    [btn('録音を破棄', R(150, 600, 36, 36), trashSvg()),
     h('span', {}, { rect: R(210, 608, 40, 20), text: '0:07' }), stop,
     btn('送信', R(524, 600, 36, 36), arrowSvg())]));
  assert(run('state').pill === true, '録音中と分からない');
  assert(run('stop').ok && stop.clicks === 1, '停止を押せていない');
  // 文字起こしは書きかけの後ろへ足されて戻ってくる
  showComposer(before + '、喋った分');
  const st = run('state');
  eq2(st.text, before + '、喋った分', '追記された入力欄を読めていない');
  assert(st.pill === false && st.hasComposer === true, '終わった姿になっていない');
  // 送信待ちの長押し。録音前の文字列へ戻す分は SetTextJs が持つ
  doc.execCommand = (cmd, _ui, text) => { composerEl.textContent = text; return true; };
  const write = new Function('WANTED', 'RESTORE', 'document', 'getComputedStyle',
    'getSelection', 'InputEvent', 'Event', setText);
  const r = JSON.parse(write(before, st.text, doc, computedStyle,
    () => ({ selectAllChildren() {} }), class {}, class {}));
  assert(r.ok, '復元が通っていない: ' + JSON.stringify(r));
  eq2(run('state').text, before, '書きかけだけに戻っていない');
});

console.log(`\n${pass} passed, ${fail} failed`);
process.exit(fail ? 1 : 0);
