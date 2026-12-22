# 実機DOM素材（fixtures-dom）

muse.ai の画面の**構造だけ**を写した素材置き場。探索JS
（音声入力の `VoiceJs`、通話の `CallScript.Js`）は、実機の作りが
変わるたびに空振りする。実機で取った構造をここへ置いておけば、
次の直しは手元で素材に当てて確かめられるし、前に直した形が
また壊れたこともテストが捕まえる。

実行は `node tests/fixtures-dom/run.mjs`。このフォルダの `*.json` を
全部読み、素材が1つも無ければその旨を出して正常終了する。

## 中身の約束（プライバシー）

- **チャット本文・題名・書きかけは入れない。** 要素の `text` は
  時刻の形（`0:21` 等）と、ボタンの中の短い文字（20文字以内）だけ。
  それ以外の要素は `text` を省くか空にする。
- 属性は安全な一覧だけ: `aria-label` / `data-testid` / `data-test-id` /
  `role` / `id` / `class` / `placeholder` / `aria-pressed` / `aria-current` /
  `type` / `contenteditable` / `disabled` / `alt` / `tabindex`、SVG の
  `d` / `points` / `x` / `y` / `width` / `height` / `rx` / `x1` / `y1` / `x2` / `y2`。
  `title` はチャット題名が入る要素があるので、ボタンのものだけ残してよい。
  `href` / `src` は入れない（必要なら `/masked` のような伏せ字）。
- 入力欄の中身が要る状態（書きかけあり等）は、`value` に同じ文字数の
  伏せ字（`"あああ"`）を置く。本文そのものは置かない。
- URL のチャットIDは伏せる（`https://muse.ai/thread/masked`）。

## ファイルの形

ファイル名は状態名そのもの（例: `dictation-recording.json`、
`dictation-recording-generating.json`、`generating.json`、`call-card.json`）。
同じ状態を別の窓幅で取ったら `dictation-recording-wide.json` のように
後ろへ足す。

```json
{
  "name": "dictation-recording",
  "source": "real",
  "capturedAt": "2026-12-22",
  "note": "窓1280幅。入力欄が消えてピルだけの姿",
  "script": "voice",
  "window": { "innerWidth": 1280, "innerHeight": 800 },
  "url": "https://muse.ai/thread/masked",
  "expect": {
    "pill": true,
    "hasComposer": false,
    "stop": "pill-stop",
    "cancel": "pill-trash",
    "mustNotClick": ["task-stop"]
  },
  "root": {
    "tag": "div",
    "attrs": { "class": "..." },
    "rect": { "left": 0, "top": 0, "width": 1280, "height": 800 },
    "css": { "position": "static" },
    "children": [ ]
  }
}
```

- `source` は `real`（実機）か `handwritten`（手書きの代表素材）。
- `script` は `voice`（既定。音声入力の探索）か `call`（通話カード）。
- 要素は `tag` / `attrs` / `rect` / `css` / `text` / `children` の入れ子。
  `rect` は `getBoundingClientRect()` の `left` / `top` / `width` / `height`。
  `css` は計算済みスタイルのうち判定に効く分だけ
  （`display` / `visibility` / `opacity` / `position` / `backgroundColor` / `filter`）。
  省いた分は「見えている静的な要素」として扱う。
- `disabled: true` と `value` は要素の直下に置いてよい
  （`attrs.disabled` でも読む）。
- video / img / canvas は、生きた属性を要素の直下に置いてよい
  （`readyState` / `videoWidth` / `videoHeight` / `complete` /
  `naturalWidth` / `width` / `height` / `paused` / `currentTime`）。
  画素の標本（`__sample`）は手書き素材用で、実機素材には要らない。

## 期待（expect）と ref

取った側が「これはピルの停止だ」と分かっている要素には、要素に
`"ref": "pill-stop"` のような印を付ける。`expect` はその印で書く。

- `pill` / `hasComposer` / `recording` / `busy`: `state` の戻り値。
- `stop` / `cancel` / `send` / `start`: その動作で押されるべき要素の ref。
  `null` なら「その動作では何も押してはいけない」。
- `mustNotClick`: どの動作でも絶対に押してはいけない ref の一覧
  （生成の停止・タスクの停止は必ずここへ入れる）。
- 通話（`script: "call"`）は `card` / `mode`（`"avatar"` か `"card"`）/
  `presentedOk` / `end` / `mustNotClick`。

`expect` が無い素材でも、テストは安全側の確認だけ回す。タスク系の
ラベル（生成を停止・タスク・`composer-stop` 等）のボタンが
`stop` / `cancel` で押されていないことと、押されたボタンが高々1つ
であることだ。だから、印を付け切れていない素材もそのまま置いてよい。
印と期待がある分だけ、判定が厳しくなる。

動作ごとにDOMは作り直す（`stop` で押した節が `cancel` の判定に
混ざらないように）。クリックで画面が変わる作りは素材には入らないので、
ここで確かめられるのは「その姿で、どれを押すか」までだ。録音→停止→
文字が入る、のような遷移は `tests/voice-script/run.mjs` の場面テストと
C# 側の状態規則（`DictationRules`）が持つ。
