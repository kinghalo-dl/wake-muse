# 実機UIA素材（2026-12-22）

親フォルダのDOM素材（`run.mjs` が読む形）とは別物なので、ここへ分けて置く。
アプリにJS実行のテストの口が無く、WebView2のデバッグポートも開いていない
（`CoreWebView2Environment.CreateAsync(null, ...)` で追加引数なし。CDPを
常時開けない判断は `Features/VoiceInject.cs` の注記どおり）ため、
実機のDOMそのものは外からは取れなかった。代わりに UIAutomation の
ControlView を窓のHWNDから読んだのがこの素材だ。

取れているもの: 役割（Button/Edit/StatusBar等）、aria由来の名前、
class、窓左上からの矩形、親子関係、パターン、焦点、値の文字数。
取れていないもの: タグ名、SVGの中身、`data-testid`、計算済みスタイル、
キャンバスや時刻のような非アクセシビリティ要素（ピルの時刻はここに
出てこない）。だから `run.mjs` へはそのまま当てられない。DOM素材を
手書き・修正するときの実物の寸法とラベルの根拠として使う。

本物のDOM素材が要るなら、アプリへテストの口を1つ足すのが近道だ。
`test-navigate.request` に `dump-dom` を足して、`ExecuteScriptAsync` で
READMEの約束どおりに伏せた構造JSONをファイルへ書く形。外へ開ける口では
なくPCのファイルへ書ける人だけが触れるので、既存のテストの口と同じ扱いでよい。

## 一覧（窓940x813、テストチャット）

| ファイル | 状態 |
|---|---|
| idle.json | 待機。入力欄あり、送信ボタンなし、マイクは右端845 |
| draft.json | 書きかけあり。送信が845に出てマイクは809へ寄る |
| recording.json | 録音中。ピルは入力欄の入れ物そのもの（122,631 769x58、役割はButton） |
| after-recording.json | 停止を押した直後。ピルはそのまま残っている（空振り） |
| pill-short-stuck.json | 停止の40秒後。まだピルのまま |
| generating.json | 生成中。入力欄の右端845に「停止」、マイク809 |
| generating-recording.json | 生成中+録音中。ピルが出ると生成の「停止」は消える |
| in-call.json | 通話中（アバター表示後）。公式カードのボタンはUIAにも出ない |

チャット本文・題名・書きかけは入っていない。既知のUIラベル以外の名前は
`nameLen` に落としてある。

## ピルの実物（recording.json）

入れ物は `rounded-32 ... cursor-text` の769x58で、役割がButton。
中は `role=status` の帯（191,648 607x24。名前は13文字で
「音声入力を聞き取っています」相当）と、録音をキャンセル（135,644）、
録音を停止（809,644）、送信（845,644）の3つ。入力欄は無い。
停止ボタンは名前つきで実在するのに、当日の実機バイナリは
`no-stop-button rec=true(stop+cancel,timer:0:04,canvas)` で空振りした。
時刻はUIAに出ないので、時刻要素から祖先を辿る特定がどこで外れたかは
この素材だけでは決められない。
