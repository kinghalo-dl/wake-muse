#!/usr/bin/env python3
"""3層をこの環境へ置く。利用者に長いプロンプトを貼らせる代わりの1行です。

  install.py            何をどこへ書くか出すだけ (既定。ファイルは触りません)
  install.py --apply    実際に置く

置くものは3つで、層ごとに置き先が違います。

  1層目  entrance.md のマーカー内側 -> ~/AGENTS.md の同じマーカーの間
         AGENTS.md は毎ターン文脈へ入る運用マニュアルなので、ここだけが常駐します。
         マーカーで挟むので、再実行しても増えず、その場だけ入れ替わります。
  2層目  skill/SKILL.md -> ~/workspace/custom-skills/wake-muse-voice/
         プロンプトに入るのは説明の1行だけで、本文は要るときに読みます。
  3層目  ledger.json が無ければ空の器を作る (既存は触りません)

~/MEMORY.md には書きません。全体メモリは日次のメモリジョブが書き換える場所で、
手順を置くと薄れます。検索で見つかるようにしたい場合のポインタ2行は表示するだけ
なので、入れるかどうかは本人の判断で、そのときも通常のメモリの経路で入れてください。
"""
import argparse, os, re, shutil, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
HOME = os.path.expanduser("~")
START, END = "<!-- wake-muse-entrance:start -->", "<!-- wake-muse-entrance:end -->"
# entrance.md と SKILL.md に書いてある置き場所。別の場所へ展開した利用者のために置き換えます
CANONICAL = "~/workspace/wake-muse/setup/voice"


def display(path):
    return "~" + path[len(HOME):] if path.startswith(HOME) else path


def entrance_block(here=HERE):
    text = open(os.path.join(here, "entrance.md"), encoding="utf-8").read()
    m = re.search(re.escape(START) + r"\n(.*?)\n" + re.escape(END), text, re.S)
    if not m:
        raise SystemExit("entrance.md にマーカーがありません")
    return m.group(1).replace(CANONICAL, display(here))


def sync_entrance(agents_path, block):
    """(新しい本文, 何をしたか) を返す。マーカーの外は1文字も触りません。"""
    old = open(agents_path, encoding="utf-8").read() if os.path.exists(agents_path) else ""
    wrapped = f"{START}\n{block}\n{END}"
    if START in old and END in old:
        new = re.sub(re.escape(START) + r".*?" + re.escape(END),
                     lambda _: wrapped, old, flags=re.S)
        return new, "置き換え" if new != old else "既に同じ"
    return ((old.rstrip() + "\n\n" + wrapped + "\n") if old else wrapped + "\n",
            "末尾に追加")


SKILL_YAML = """name: wake_muse_voice
title: Wake Muse Voice
description: 声で来た命令が動詞の口 (do.py) で転んだときと、初回セットアップのときに読む詳細手順書。普段の即応は AGENTS.md に常駐する短い入口だけで済ませ、この本文は毎回読まない。候補が割れた・既定値が未決定・作業場所・初めての用事を覚える・通話の終わり方・失敗の切り分けがここにある。
category: Work and knowledge
include_in_prompt: true
"""

MEMORY_POINTER = """- 音声命令の即応は3層で、常駐するのは `~/AGENTS.md` の「音声命令の即応」だけです（正本は {here}/entrance.md）。詳細手順書と台帳は命令のたびに読みません。
- 動詞・台帳・スクリプトの実体は {here}/（`do.py` が台帳を解決し、候補が割れたときだけ構造化して返します）。"""


def main(a):
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--apply", action="store_true",
                    help="実際に書く (既定は表示だけ)")
    ap.add_argument("--agents", default=os.path.join(HOME, "AGENTS.md"))
    ap.add_argument("--skills-dir",
                    default=os.path.join(HOME, "workspace/custom-skills/wake-muse-voice"))
    o = ap.parse_args(a)
    block = entrance_block()
    new_agents, how = sync_entrance(o.agents, block)
    skill_src = os.path.join(HERE, "skill/SKILL.md")
    ledger = os.path.join(HERE, "ledger.json")
    print(f"1層目  {display(o.agents)} へ入口 {len(block.splitlines())}行を{how} "
          f"(マーカー {START} の間だけ)")
    print(f"2層目  {display(o.skills_dir)}/ へ SKILL.md と skill.yaml")
    print(f"3層目  台帳は{'既にあるので触りません' if os.path.exists(ledger) else '空の器を作ります'} "
          f"({display(ledger)})")
    print("\n全体メモリへは書きません。入れたい場合のポインタはこの2行だけです:\n")
    print(MEMORY_POINTER.format(here=display(HERE)))
    if not o.apply:
        print("\n表示だけです。置くなら --apply を付けてください。")
        return 0
    if os.path.exists(o.agents):
        shutil.copy2(o.agents, o.agents + ".bak-wake-muse")
    open(o.agents, "w", encoding="utf-8").write(new_agents)
    os.makedirs(o.skills_dir, exist_ok=True)
    open(os.path.join(o.skills_dir, "SKILL.md"), "w", encoding="utf-8").write(
        open(skill_src, encoding="utf-8").read().replace(CANONICAL, display(HERE)))
    open(os.path.join(o.skills_dir, "skill.yaml"), "w", encoding="utf-8").write(SKILL_YAML)
    if not os.path.exists(ledger):
        import ledger as L
        L.save(L.template(), ledger)
    print("\n置きました。次のターンから入口が文脈に入ります。")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
