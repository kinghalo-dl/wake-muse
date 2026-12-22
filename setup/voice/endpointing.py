#!/usr/bin/env python3
"""無音判定 (言い終わりの判定) の可変式。正本はここで、C# 側は同じ値を JSON で読む。

考え方は「固定の無音時間1つで決めない」。短い命令は短い無音で素早く送り、
長く話している途中や、続きがありそうな終わり方では長めに待つ。

  待ち時間 = clamp( (土台(発話の長さ) + 語尾の加算) x 利用者の倍率, 下限, 上限 )

語尾は Vosk の途中結果の末尾だけ見る。精度は要らない。文全体を正しく
読む必要はなく、「けど / から / ので」で止まっているかどうかだけ分かれば
足りる。合言葉用の Vosk は文法が合言葉周辺に絞られていて、そのままでは
語尾は1語も出てこない ([unk] になる) ので、アプリは発話中だけ文法なしの
認識器を併走させています (WakeWordListener の語尾認識器)。

「て」を強い合図にしないのが肝です。「音楽を止めて」は「て」で終わる
言い切りで、ここで長く待つと短い命令が全部遅くなります。「て」は弱い合図
(+350ms) に留め、「けど / から / ので / のに」と、助詞でぶつ切れになって
いる形を強い合図にします。疑問形 (わかる？) は中立です。例文のように
疑問のあとへ依頼が続くこともあるので、短くも長くもしません。

利用者が触るのは倍率1つだけです。「もっと待って」「もっと早く送って」で
1.25倍ずつ動き、個々の ms は見せません。台帳の defaults.voice.wait_scale
が正本で、do.py voice.wait がここで個々の ms まで展開した config を
アプリ側の動詞 voice.wait へ送り、アプリが自分の voice フォルダの
endpointing.json へ原子的に書きます。アプリは発話のたびに更新時刻を
見て読み直すので、「もっと待って」と言った直後の一言から効きます。

合言葉のあと「続きを待つ時間」(設定画面、既定1.5秒) とは別の待ちです。
あちらは合言葉だけで通話へ行くか、続きの命令を録るかの分岐で、こちらは
録り始めた発話を無音のどこで言い終わりとみなすかです。このファイルは
後者だけを持ちます。

式は C# 側 (src/VoiceVerbs/Endpointing.cs) にも同じものがあります。
値を変えるときは、ここの DEFAULTS と向こうの既定値、それと両側の
テストの期待値を一緒に直してください。片方だけ直して食い違うのが
一番困ります。
"""
import json, os, re, unicodedata

DEFAULTS = {
    "schema": 1,
    # 土台。発話 (無音を除いた声の合計) の長さで3段
    "base_short_ms": 600, "short_under_sec": 3.0,
    "base_mid_ms": 950, "mid_under_sec": 7.0,
    "base_long_ms": 1200,
    # 語尾の加算
    "strong_continuation_ms": 900,
    "weak_continuation_ms": 350,
    "filler_ms": 700,
    "complete_ms": -100,
    "min_ms": 450, "max_ms": 2600,
    "scale": 1.0, "scale_min": 0.6, "scale_max": 1.8, "scale_step": 1.25,
    # 判定の外側の上限。ここは倍率で動かさない
    "no_speech_timeout_ms": 4000,   # 合言葉のあと何も言わない
    "max_utterance_sec": 90,
    "tail_recheck_ms": 100,         # 無音の間も Vosk の途中結果を見直す間隔
    "vad_hangover_ms": 150,         # 声の途切れ (促音・子音) を無音の始まりにしない
}

# 強い合図: 接続助詞で止まっている、または格助詞でぶつ切れになっている。
# Vosk は助詞を落としたり別の語にしたりするので、表記は緩めに持つ。
STRONG = ("けど", "けれど", "けども", "から", "ので", "のに", "たら", "れば",
          "ながら", "たり", "つつ", "というか", "っていうか", "とか", "やら")
# 格助詞・係助詞のぶつ切れ。1文字なので誤検出を避けて語の切れ目で見る
PARTICLE = ("は", "が", "を", "に", "へ", "も", "と", "の", "で")
WEAK = ("て", "し", "てて", "って")
FILLER = ("えっと", "えーと", "ええと", "あの", "あのー", "うーん", "うん",
          "まあ", "その", "なんか", "えー", "あー")
COMPLETE = ("ください", "お願いします", "お願い", "です", "ます", "だよ",
            "ね", "よ", "かね", "かな")


def normalize(text):
    """Vosk の出力 (語が空白区切り) を語尾判定できる形へ。"""
    t = unicodedata.normalize("NFKC", text or "")
    t = t.replace("[unk]", " ")
    return [w for w in re.split(r"[\s、。,.\?？!！]+", t) if w]


def classify_tail(text):
    """(種別, 当たった語尾)。種別は strong / filler / weak / complete / neutral / none。"""
    words = normalize(text)
    if not words:
        return "none", ""
    joined = "".join(words)
    last = words[-1]
    for s in FILLER:
        if last == s or joined.endswith(s):
            return "filler", s
    for s in STRONG:
        if joined.endswith(s):
            return "strong", s
    if last in PARTICLE:            # 語として独立して出た助詞だけ。語中は数えない
        return "strong", last
    for s in COMPLETE:
        if joined.endswith(s):
            return "complete", s
    for s in WEAK:
        if joined.endswith(s):
            return "weak", s
    return "neutral", last


def wait_ms(speech_sec, tail_text="", p=None):
    """無音がこの長さ続いたら言い終わりとみなす、という ms と内訳。"""
    p = {**DEFAULTS, **(p or {})}
    if speech_sec < p["short_under_sec"]:
        base, band = p["base_short_ms"], "short"
    elif speech_sec < p["mid_under_sec"]:
        base, band = p["base_mid_ms"], "mid"
    else:
        base, band = p["base_long_ms"], "long"
    kind, hit = classify_tail(tail_text)
    add = {"strong": p["strong_continuation_ms"], "filler": p["filler_ms"],
           "weak": p["weak_continuation_ms"], "complete": p["complete_ms"]}.get(kind, 0)
    if kind == "weak" and band == "short":
        # 「音楽を止めて」は「て」で終わる言い切り。短い発話では弱い合図を
        # 数えない。ここを数えると一番多い短い命令が全部 350ms 遅くなる。
        add = 0
    raw = (base + add) * p["scale"]
    ms = int(round(max(p["min_ms"], min(p["max_ms"], raw))))
    return ms, {"band": band, "base_ms": base, "tail_kind": kind, "tail_hit": hit,
                "tail_ms": add, "scale": p["scale"], "clamped": ms != int(round(raw))}


def render_config(scale=1.0, **over):
    """PC へ置く endpointing.json の中身。アプリはこれだけ読む。"""
    p = {**DEFAULTS, **over}
    p["scale"] = max(p["scale_min"], min(p["scale_max"], round(float(scale), 3)))
    p["tails"] = {"strong": list(STRONG), "particle": list(PARTICLE),
                  "weak": list(WEAK), "filler": list(FILLER), "complete": list(COMPLETE)}
    p["_note"] = ("Muse 側の台帳 defaults.voice.wait_scale から生成。手で直しても次の"
                  "voice.wait で上書きされます。アプリは発話のたびに mtime を見て読み直す。")
    return p


if __name__ == "__main__":
    for sec, t in [(1.5, "ミューズ 音楽 を 止め て"), (5.2, "どう なった か わかる"),
                   (3.3, "さっき の 動画 の 字幕 な ん だ けど"),
                   (9.1, "週末 は 大会 と 重なる から"), (11.5, "考え て おい て"),
                   (2.0, "音楽 を 止めて ください"), (6.0, "えっと")]:
        ms, why = wait_ms(sec, t)
        print(f"{sec:5.1f}秒 {t:34} -> {ms}ms  {why}")
    print(json.dumps(render_config(), ensure_ascii=False)[:200], "...")
