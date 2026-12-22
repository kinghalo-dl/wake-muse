# 機能を足す場所

ここに `<名前>.py` を置くと、`do.py custom.<名前>` で呼べるようになります。wake-muse 本体や `do.py` は書き換えなくて済みます。

置いたファイルは git の対象外です。wake-muse を更新するときは、このフォルダを消さずに上書きしてください。

## 書き方

- **引数:** 呼ぶときに付けた言葉が、そのまま `sys.argv[1:]` に入ります。
- **説明:** ファイルの先頭に、何をするものかと引数を書きます。`do.py custom.list` に出て、Muse はこれを見て使うかどうかを決めます。
- **返事:** `print` した文字を、Muse がそのまま読み上げます。
- **失敗:** エラーで終わると、失敗したと Muse に伝わります。
- **名前:** 文字、数字、`_`、`-` が使えます。`_` で始まるファイルと `list.py` は、命令として扱いません。

例: `dice.py`

```python
"""サイコロを振る。引数は面の数（省略すると6）"""
import random, sys

faces = int(sys.argv[1]) if len(sys.argv) > 1 else 6
print(f"{random.randint(1, faces)}が出ました。")
```

```bash
python3 do.py custom.dice 20
```

## PC を動かす

JSON で返すと、`steps` に書いた命令を `do.py` が順番に PC へ送ります。

例: `focus.py`

```python
"""集中モード。再生を止めて音量を下げる"""
import json

print(json.dumps({"say": "集中モードにしました。",
                  "steps": ["media.stop", "volume.set 10"]}))
```

| 項目 | 中身 |
|---|---|
| `say` | 読み上げる一文 |
| `steps` | PC への命令。書き方は `do.py` の引数と同じ |
| `ok` | `false` にすると失敗の扱いになり、`say` が理由になります |
| `data` | Muse に渡したい値（任意） |

`steps` に使えるのは、`media.*`、`volume.*`、`app.open`、`url.open`、`memo.add`、`weather`、`status`、`window.list`、`window.focus`、`routine.run`、`shortcut.run`、`call.end` です。別の `custom` は呼べません。

## 時間のかかるもの

プログラムは25秒で打ち切られます。アラームのように後で動くものは、待つ処理を別のプロセスとして起動し、本体はすぐに終わらせてください。時刻が来たら、そのプロセスから `do.py` を呼びます。`do.py` の場所は環境変数 `WAKE_MUSE_DO` に入っています。

PC で音を鳴らすには、その時刻に wake-muse が起動していて、PC 操作のスイッチがオンになっている必要があります。

## 注意

ここに置いたものは、声の一言で確認なしに動きます。ファイルの削除や電源の操作のような、取り消せないことは入れないでください。
