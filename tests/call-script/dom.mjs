// CallScript.Js を机上で走らせるための最小のDOM。
// jsdom を入れてもレイアウトは返ってこない（getBoundingClientRect が全部0）ので、
// 箱の寸法はフィクスチャが持ち、こちらは CallScript が書いた #wake-style を
// 読んで「隠れた要素は0、アバターとカードはCSSの寸法」という形だけを再現する。
// ブラウザの描画そのものの代わりにはならない。確かめられるのは、どれを選ぶか、
// 何を隠すか、隠した後も押せるか、後始末で戻るか、まで。

function splitSelectors(sel) {
  const out = [];
  let cur = '', quote = null, depth = 0;
  for (const ch of sel) {
    if (quote) { cur += ch; if (ch === quote) quote = null; continue; }
    if (ch === '"' || ch === "'") { quote = ch; cur += ch; continue; }
    if (ch === '[') depth++;
    if (ch === ']') depth--;
    if (ch === ',' && depth === 0) { out.push(cur.trim()); cur = ''; continue; }
    cur += ch;
  }
  if (cur.trim()) out.push(cur.trim());
  return out;
}

function matchesOne(el, sel) {
  if (!el || el.nodeType !== 1) return false;
  if (sel === '*') return true;
  const attrRe = /\[([^\]=*]+)(?:(\*?=)"([^"]*)")?\]/g;
  let m, rest = sel;
  const attrs = [];
  while ((m = attrRe.exec(sel))) { attrs.push(m); rest = rest.replace(m[0], ''); }
  rest = rest.trim();
  if (rest && rest !== '*') {
    if (rest.startsWith('#')) { if (el.id !== rest.slice(1)) return false; }
    else if (rest.startsWith('.')) {
      if (!(el.getAttribute('class') || '').split(/\s+/).includes(rest.slice(1))) return false;
    } else if (el.tagName.toLowerCase() !== rest.toLowerCase()) return false;
  }
  for (const [, name, op, val] of attrs) {
    const got = el.getAttribute(name);
    if (got === null) return false;
    if (op === '=' && got !== val) return false;
    if (op === '*=' && !got.includes(val)) return false;
  }
  return true;
}
const matches = (el, sel) => splitSelectors(sel).some(s => matchesOne(el, s));

class Node {
  constructor() { this.parentNode = null; this.ownerDocument = null; }
  get parentElement() { return this.parentNode && this.parentNode.nodeType === 1 ? this.parentNode : null; }
  get isConnected() {
    let n = this;
    while (n) { if (n === this.ownerDocument?.body || n === this.ownerDocument?.head) return true; n = n.parentNode; }
    return false;
  }
  remove() {
    if (this.parentNode) {
      const i = this.parentNode._nodes.indexOf(this);
      if (i >= 0) this.parentNode._nodes.splice(i, 1);
      this.parentNode = null;
    }
  }
}

export class Comment extends Node {
  constructor(text) { super(); this.nodeType = 8; this.textContent = text; }
}

export class El extends Node {
  constructor(tag, attrs = {}, opts = {}, children = []) {
    super();
    this.nodeType = 1;
    this.tagName = tag.toUpperCase();
    this.attrs = new Map(Object.entries(attrs).map(([k, v]) => [k, String(v)]));
    this._nodes = [];
    this._text = opts.text || '';
    this._rect = opts.rect || { left: 0, top: 0, width: 0, height: 0 };
    this._css = opts.css || {};
    this.style = { cssText: '' };
    this.clicks = 0;
    this.onClick = opts.onClick || null;
    this.disabled = !!opts.disabled;
    // video / img / canvas の生きた属性と、標本の中身
    for (const k of ['readyState','videoWidth','videoHeight','complete','naturalWidth','naturalHeight',
                     'width','height','__sample','__tainted','__center','href',
                     'paused','ended','currentTime','duration','srcObject','currentSrc','muted',
                     '__playReject','__pauseOnMove'])
      if (k in opts) this[k] = opts[k];
    for (const c of children) this.appendChild(c);
    const self = this;
    this.dataset = new Proxy({}, {
      get: (_, k) => { const v = self.getAttribute('data-' + kebab(k)); return v === null ? undefined : v; },
      set: (_, k, v) => { self.setAttribute('data-' + kebab(k), String(v)); return true; },
      deleteProperty: (_, k) => { self.removeAttribute('data-' + kebab(k)); return true; },
      has: (_, k) => self.hasAttribute('data-' + kebab(k)),
    });
  }
  // 実DOMと同じく children は要素だけ（コメントの置き場は入らない）
  get children() { return this._nodes.filter(c => c.nodeType === 1); }
  get childNodes() { return this._nodes; }
  get id() { return this.getAttribute('id') || ''; }
  set id(v) { this.setAttribute('id', v); }
  getAttribute(n) { return this.attrs.has(n) ? this.attrs.get(n) : null; }
  setAttribute(n, v) { this.attrs.set(n, String(v)); }
  removeAttribute(n) { this.attrs.delete(n); }
  hasAttribute(n) { return this.attrs.has(n); }
  get textContent() { return this._text + this.children.filter(c => c.nodeType === 1).map(c => c.textContent).join(''); }
  set textContent(v) { this._text = String(v); for (const c of this._nodes) c.parentNode = null; this._nodes = []; }
  // 子要素をざっと書き下したもの。形の判定が path の d を見る分に足りればよい
  get innerHTML() {
    return this.children.map(c => `<${c.tagName.toLowerCase()} `
      + [...c.attrs].map(([k, v]) => `${k}="${v}"`).join(' ') + `>${c.innerHTML}</${c.tagName.toLowerCase()}>`).join('');
  }
  get innerText() {
    // Chrome は display:none の中の innerText を空で返す。そこは再現しておく
    if (this.ownerDocument && layout(this).hidden) return '';
    return this.textContent;
  }
  appendChild(c) {
    const wasConnected = c.isConnected;
    if (c.parentNode) c.remove();
    c.parentNode = this;
    adopt(c, this.ownerDocument);
    this._nodes.push(c);
    // ブラウザによっては、ドキュメントから外れた video の再生が止まる。
    // __pauseOnMove を付けた映像だけ、その振る舞いを再現する
    if (wasConnected && c.nodeType === 1)
      for (const v of [c, ...c.querySelectorAll('video')])
        if (v.tagName === 'VIDEO' && v.__pauseOnMove) v.paused = true;
    return c;
  }
  // video.play()。__playReject の回は自動再生制限と同じく約束を弾く
  play() {
    this.playCalls = (this.playCalls || 0) + 1;
    if (this.__playReject) {
      const e = new Error('play() rejected'); e.name = 'NotAllowedError';
      return Promise.reject(e);
    }
    this.paused = false;
    return Promise.resolve();
  }
  insertBefore(c, ref) {
    if (c.parentNode) c.remove();
    const i = ref ? this._nodes.indexOf(ref) : -1;
    c.parentNode = this;
    adopt(c, this.ownerDocument);
    if (i < 0) this._nodes.push(c); else this._nodes.splice(i, 0, c);
    return c;
  }
  contains(n) { let x = n; while (x) { if (x === this) return true; x = x.parentNode; } return false; }
  closest(sel) { let x = this; while (x && x.nodeType === 1) { if (matches(x, sel)) return x; x = x.parentNode; } return null; }
  querySelectorAll(sel) {
    const out = [];
    (function walk(el) {
      for (const c of el.children) {
        if (c.nodeType !== 1) continue;
        if (matches(c, sel)) out.push(c);
        walk(c);
      }
    })(this);
    return out;
  }
  querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
  getBoundingClientRect() { return layout(this).rect; }
  click() {
    if (this.disabled) return;
    this.clicks++;
    if (this.onClick) this.onClick(this);
  }
  // 音声入力のJSが入力欄へ触る分の最小の口。焦点もイベントの配送も
  // 再現しない。確かめられるのは、どれを押して何を書いたかまで
  focus() { this.focused = true; }
  dispatchEvent() { return true; }
  // 標本用の canvas。描く元の __sample（[r,g,b,a] か四隅の配列）をそのまま返す
  getContext() {
    if (this.tagName !== 'CANVAS') return null;
    const ctx = {
      _src: null,
      drawImage(src) { this._src = src; },
      getImageData(x, y, w, h) {
        const src = this._src;
        if (src?.__tainted) throw new Error('SecurityError: tainted canvas');
        const data = new Uint8ClampedArray(w * h * 4);
        const sample = src?.__sample ?? [0, 0, 0, 255];
        const corners = Array.isArray(sample[0]) ? sample : [sample, sample, sample, sample];
        for (let py = 0; py < h; py++) for (let px = 0; px < w; px++) {
          // 真ん中にはキャラがいる。全面が四隅の色だと、始まった直後の
          // 真っ黒なコマと区別がつかなくなる
          const center = px >= w/3 && px < w*2/3 && py >= h/3 && py < h*2/3;
          const q = center ? (src.__center ?? [230, 215, 190, 255])
            : corners[(py < h / 2 ? 0 : 2) + (px < w / 2 ? 0 : 1)];
          const i = (py * w + px) * 4;
          data[i] = q[0]; data[i+1] = q[1]; data[i+2] = q[2]; data[i+3] = q[3] ?? 255;
        }
        return { data };
      },
    };
    return ctx;
  }
}
function kebab(k) { return String(k).replace(/[A-Z]/g, c => '-' + c.toLowerCase()); }
function adopt(n, doc) {
  if (!doc) return;
  n.ownerDocument = doc;
  if (n._nodes) for (const c of n._nodes) adopt(c, doc);
}

function cssRule(doc, name) {
  const s = doc?.getElementById('wake-style');
  if (!s) return null;
  const m = s.textContent.match(new RegExp('\\[data-wake-' + name + '\\]\\{([^}]*)\\}'));
  return m ? m[1] : null;
}
const px = (rule, prop) => {
  const m = rule?.match(new RegExp('(?:^|;)' + prop + ':([\\d.]+)px'));
  return m ? parseFloat(m[1]) : null;
};

// #wake-style を読んで箱を決める。隠れた枝は0、カードとアバターはCSSの寸法、
// カード表示の transform scale はカードの箱にだけ掛ける
// （中の要素まで拡げる再現はしていない。CallScript は測る前にCSSを外すので、
//   そこの正確さは判定に効かない）。
function layout(el) {
  const doc = el.ownerDocument;
  const style = doc?.getElementById('wake-style');
  const zero = { left: 0, top: 0, width: 0, height: 0, right: 0, bottom: 0 };
  if (style && /\[data-wake-hidden\]\{display:none/.test(style.textContent)
      && el.closest('[data-wake-hidden]'))
    return { hidden: true, rect: zero };
  // 右チャットの電話ボタン。別のstyleに置いてあるので、こちらも読む
  const phoneStyle = doc?.getElementById('wake-phone-hide-style');
  if (phoneStyle && /\[data-wake-phone-hidden\]\{display:none/.test(phoneStyle.textContent)
      && el.closest('[data-wake-phone-hidden]'))
    return { hidden: true, rect: zero };
  const win = doc?._window || { innerWidth: 430, innerHeight: 700 };
  const centered = (w, h) => ({ hidden: false, rect: {
    left: (win.innerWidth - w) / 2, top: (win.innerHeight - h) / 2, width: w, height: h,
    right: (win.innerWidth + w) / 2, bottom: (win.innerHeight + h) / 2 } });
  if (style && el.hasAttribute('data-wake-avatar')) {
    const r = cssRule(doc, 'avatar');
    if (r) return centered(px(r, 'width'), px(r, 'height'));
  }
  if (style && el.hasAttribute('data-wake-keep')) {
    const r = cssRule(doc, 'avatar');
    if (r) return centered(px(r, 'width'), px(r, 'height'));
  }
  if (style && el.hasAttribute('data-wake-card')) {
    const r = cssRule(doc, 'card');
    if (r) {
      const scale = parseFloat(r.match(/scale\(([\d.]+)\)/)?.[1] || '1');
      return centered(px(r, 'width') * scale, px(r, 'height') * scale);
    }
  }
  const b = el._rect;
  return { hidden: false, rect: { ...b, right: b.left + b.width, bottom: b.top + b.height } };
}

export class Document {
  constructor(win) {
    this._window = win;
    this.head = new El('head'); this.body = new El('body');
    this.head.ownerDocument = this; this.body.ownerDocument = this;
    this.listeners = [];
    this.title = 'muse';
    this.visibilityState = 'visible';
  }
  createElement(tag) { const e = new El(tag); e.ownerDocument = this; return e; }
  createComment(t) { const c = new Comment(t); c.ownerDocument = this; return c; }
  getElementById(id) {
    return [...this.head.querySelectorAll('*'), ...this.body.querySelectorAll('*')]
      .find(e => e.id === id) || null;
  }
  querySelectorAll(sel) { return [...this.head.querySelectorAll(sel), ...this.body.querySelectorAll(sel)]; }
  querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
  contains(n) { return this.body.contains(n) || this.head.contains(n); }
  addEventListener(type, fn, capture) { this.listeners.push({ type, fn, capture }); }
}

export function computedStyle(el) {
  const base = { display: 'block', visibility: 'visible', opacity: '1', position: 'static',
    backgroundColor: 'rgba(0, 0, 0, 0)', filter: 'none' };
  const s = { ...base, ...el._css };
  // display:none でも色はクラスから解ける、という Chrome の振る舞いに合わせる。
  // ここを空にすると「赤い終了ボタン」の経路を実際より弱く試すことになる
  if (el.ownerDocument && layout(el).hidden) s.display = 'none';
  return s;
}
