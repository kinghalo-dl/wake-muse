#!/usr/bin/env python3
"""声で来た命令を1行で終わらせる道具。

  do.py media.stop / media.pause / media.resume / media.next / media.prev / media.now
  do.py media.play "<アーティスト> <曲名>"
  do.py media.play "<チャンネルや大会の名前>" --kind video --channel
  do.py volume.set 30 / volume.set いつもの / volume.up / volume.down / volume.mute / volume.get
  do.py app.open <名前>          台帳に登録したアプリを呼び方で開く
  do.py url.open <名前かURL> / memo.add "<本文>" / weather [今日|明日|明後日] / status
  do.py routine.run <名前> / shortcut.run <名前か言い方>
  do.py default.set 音楽 Spotify / default.undo
  do.py call.end                  今の通話を終わらせる（判断は叩く側。アプリは推測しない）
  do.py voice.wait もっと待って   言い終わりの判定で無音を待つ長さ（もっと早く送って / ふつう / 今は？ / sync）
  do.py voice.sensitivity もっと敏感に  合言葉の感度（誤爆が多い / ふつう / sync）
  do.py custom.<名前> ... / custom.list  本人が custom/ に足したプログラムと、その一覧

台帳はこのスクリプトが解決します。呼び側 (Muse) が台帳を読む必要は
ありません。候補が割れたときだけ status="ambiguous" で候補 (id / label /
rerun) を返し、既定値が未決定のときは status="no_default" で聞くこと1つと、
保存してから元の用事までをやる1行を返します。

PC へ送るのは kind="verb" だけです。生のシェルはここにありません。声で
頼まれた動詞の範囲と、それ以外のPC作業を分けるためです。シェルが要る
作業は setup/muse_bridge.py の側で、始める前の確認を通してからやります。

戻り値は常に1個の JSON で、ok / status / say / data / error を持ちます。
say はそのまま読み上げられる一文の候補です。資格情報は環境変数
(WAKE_MUSE_URL / WAKE_MUSE_EMAIL / WAKE_MUSE_PASSWORD) から受け取り、
ファイルにもログにも書きません。

共通: --dry-run (送る中身だけ) --say (一文だけ) --monitor <呼び方>
      --service <名前> --one-off --scene <場面> --timeout <秒>
"""
import ast, json, os, re, shlex, subprocess, sys, tempfile, time
import urllib.error, urllib.parse, urllib.request, uuid

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import endpointing as EP
import ledger as L

DO_PATH = os.path.join(HERE, "do.py")
CACHE = os.path.join(HERE, ".cache")
CUSTOM_DIR = os.path.join(HERE, "custom")
CUSTOM_TIMEOUT = 25
URGENT = {"media.stop", "media.pause", "volume.set", "volume.up",
          "volume.down", "volume.mute"}
STEP_VERBS = {"media.play", "media.stop", "media.pause", "media.resume",
              "media.next", "media.prev", "media.now", "media.seek",
              "volume.set", "volume.up", "volume.down", "volume.mute",
              "volume.get", "app.open", "url.open", "memo.add", "status",
              "weather", "window.list", "window.focus", "routine.run",
              "shortcut.run", "call.end"}
LOCAL_VERBS = {"shortcut.save", "routine.save", "scene.save", "link.save",
               "app.save", "app.list", "scope.save", "default.set",
               "default.undo", "default.trial-failed", "correction.note",
               "correction.decline", "weather.set-place"}
VALUED = {"--id": "id", "--service": "service", "--monitor": "monitor",
          "--kind": "kind", "--scene": "scene", "--where": "where",
          "--note": "note", "--label": "label", "--path": "path",
          "--uri": "uri", "--app-id": "app_id", "--process": "process",
          "--arguments": "arguments", "--working-dir": "working_dir",
          "--folder": "folder", "--latitude": "latitude",
          "--longitude": "longitude", "--timezone": "timezone",
          "--source": "source", "--timeout": "timeout", "--ledger": "ledger"}
REPEATED = {"--alias": "aliases", "--phrase": "phrases", "--step": "steps",
            "--allow": "allow", "--also": "also", "--default": "defaults"}
BOOLS = {"--dry-run": "dry_run", "--one-off": "one_off", "--usual": "usual",
         "--channel": "channel", "--force": "force", "--new": "new",
         "--verified": "verified", "--say": "say_only", "--yes": "yes",
         "--resolve": "resolve", "--no-resolve": "no_resolve", "--get": "get"}


def parse(argv):
    args, opt, i = [], {}, 0
    while i < len(argv):
        a = argv[i]
        if a in VALUED:
            opt[VALUED[a]] = argv[i + 1] if i + 1 < len(argv) else ""
            i += 2
        elif a in REPEATED:
            opt.setdefault(REPEATED[a], []).append(
                argv[i + 1] if i + 1 < len(argv) else "")
            i += 2
        elif a in BOOLS:
            opt[BOOLS[a]] = True
            i += 1
        elif a.startswith("--") and "=" in a:
            k, v = a.split("=", 1)
            if k in VALUED:
                opt[VALUED[k]] = v
            i += 1
        else:
            args.append(a)
            i += 1
    return args, opt


def parse_for(verb, argv):
    """足したプログラムの引数は、こちらの指定と混ぜずにそのまま渡します。"""
    if not is_custom(verb):
        return parse(argv)
    own = {"--dry-run", "--say"}
    return [a for a in argv if a not in own], {BOOLS[a]: True for a in argv if a in own}


def envelope(verb, ok=True, say="", data=None, error=None, degraded=None,
             transport="verb", ms=None):
    return {"ok": ok, "status": "ok" if ok else (error or {}).get("code", "error"),
            "verb": verb, "say": say, "data": data or {}, "error": error,
            "degraded": degraded or [], "transport": transport, "ms": ms}


def fail(verb, code, message, say=None, hint=None, **kw):
    return envelope(verb, ok=False, say=say or message,
                    error={"code": code, "message": message, "hint": hint}, **kw)


def call_line(verb, args=(), opt=None, extra=None):
    """元の呼び出しを1行に組み立て直します。rerun は本番の1行です。"""
    o = {k: v for k, v in (opt or {}).items()
         if k not in ("dry_run", "say_only", "no_resolve") and not k.startswith("_")}
    o.update(extra or {})
    parts = [f"python3 {shlex.quote(DO_PATH)}", verb] + \
        [shlex.quote(str(a)) for a in args]
    inv = {v: k for k, v in VALUED.items()}
    for k in ("id", "service", "monitor", "kind", "scene", "where"):
        if o.get(k):
            parts += [inv[k], shlex.quote(str(o[k]))]
    invb = {v: k for k, v in BOOLS.items()}
    parts += [invb[k] for k in ("one_off", "usual", "channel", "force", "new", "yes")
              if o.get(k)]
    return " ".join(parts)


def ambiguous(verb, query, candidates, source, say=None, hint=None):
    labels = "と".join(c["label"] for c in candidates[:3])
    return fail(verb, "ambiguous", f"{query} は {len(candidates)}件に当たります",
                say=say or (f"{labels}、どちらですか。" if len(candidates) == 2
                            else f"{labels} のどれですか。"),
                hint=hint or ("文脈で1つに決まるなら聞かずにその rerun を実行。"
                              "決まらなければ候補を2つ3つまで添えて1回だけ聞く。"
                              "今回の選択で台帳は変わらない"),
                transport="local",
                data={"query": query, "source": source, "choice": "one_off",
                      "candidates": candidates[:3]})


def no_default(verb, field, question, say, candidates=None, save_template=None):
    return fail(verb, "no_default", f"{field} が台帳で未決定です", say=say,
                hint=("本人に1つだけ聞く。推測で埋めない。候補の rerun は"
                      "保存してから元の用事までを1行でやる"),
                transport="local",
                data={"field": field, "question": question,
                      "choice": "persistent", "candidates": candidates or [],
                      "save_template": save_template})


def entry_candidates(verb, args, opt, entries, keys, prefix=""):
    out = []
    for k in keys:
        e = (entries or {}).get(k) or {}
        c = {"id": prefix + k, "label": e.get("label") or k,
             "rerun": call_line(verb, args, opt, {"id": prefix + k})}
        bits = [e.get("url"), e.get("note"),
                "呼び方: " + "、".join(e["aliases"]) if e.get("aliases") else None]
        if any(bits):
            c["detail"] = " / ".join(b for b in bits if b)
        out.append(c)
    return out


def service_candidates(led, grp, verb, args, opt):
    inv = {k: v for k, v in ((led.get("candidates") or {}).get("services") or {}).items()
           if grp in L.service_groups(v)}
    src, source = ((inv, "inventory") if inv else
                   ({k: v for k, v in L.KNOWN_SERVICES.items()
                     if grp in L.service_groups(v)}, "known"))
    original = call_line(verb, args, opt)
    return [{"id": k, "label": (v or {}).get("label") or k, "source": source,
             "rerun": f"{call_line('default.set', [f'defaults.{grp}.service', k])} && {original}"}
            for k, v in src.items()]


def monitor_rect(led, name):
    """配置は本筋ではないので、決まらなくても止めずに劣化として残します。"""
    if not name:
        return None, None
    key, hits = L.find(led.get("monitors"), name)
    if not key:
        return None, f"モニター {name} が台帳にないので配置はしていません"
    rect = (led["monitors"][key] or {}).get("rect")
    return rect, (None if rect else f"{key} の rect が未実測なので配置はしていません")


def clean(d):
    return {k: v for k, v in d.items() if v is not None and v != ""}


def step(logical, app_verb, args=None, degraded=(), meta=None):
    return {"logical": logical,
            "call": {"verb": app_verb, "args": clean(args or {})},
            "degraded": [d for d in degraded if d], "meta": meta or {}}


# ------------------------------------------------------------- YouTube の解決
# 音楽は公式を先に取り、ライブ版やカバーしか無ければ選ばずに聞きます。
# 「〇〇つけて」は今やっているライブが答えで、配信予定はライブではありません。
def _yt_text(r):
    r = r or {}
    return r.get("simpleText") or "".join(x.get("text", "")
                                          for x in r.get("runs") or [])


def _yt_walk(o, key, out):
    if isinstance(o, dict):
        if key in o:
            out.append(o[key])
        for v in o.values():
            _yt_walk(v, key, out)
    elif isinstance(o, list):
        for v in o:
            _yt_walk(v, key, out)


def _norm(s):
    return re.sub(r"[\s・\-_~〜!！?？'\"「」『』【】\[\]()（）/／|｜:：,、.。]",
                  "", (s or "")).lower()


def _fetch(url, timeout=8):
    req = urllib.request.Request(url, headers={
        "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64)",
        "Accept-Language": "ja"})
    return urllib.request.urlopen(req, timeout=timeout).read().decode("utf-8", "ignore")


def youtube_search(query, timeout=8):
    """公開検索ページから動画とチャンネルを拾います。失敗したら None。

    ライブ絞り込みは使いません。ライブが無いときに無関係なライブを
    返してくるためです。
    """
    try:
        html = _fetch("https://www.youtube.com/results?search_query="
                      + urllib.parse.quote(query), timeout)
        m = (re.search(r"var ytInitialData = (\{.*?\});</script>", html, re.S)
             or re.search(r'ytInitialData"\] = (\{.*?\});', html, re.S))
        data = json.loads(m.group(1))
    except Exception:
        return None
    raw, chans = [], []
    _yt_walk(data, "videoRenderer", raw)
    _yt_walk(data, "channelRenderer", chans)
    vids, seen = [], set()
    for i, v in enumerate(raw):
        vid = v.get("videoId")
        if not vid or vid in seen:
            continue
        seen.add(vid)
        views = _yt_text(v.get("viewCountText"))
        live = "視聴中" in views or any(
            (o.get("thumbnailOverlayTimeStatusRenderer") or {}).get("style") == "LIVE"
            for o in v.get("thumbnailOverlays") or [])
        length, sec = _yt_text(v.get("lengthText")), None
        if re.fullmatch(r"[\d:]+", length or ""):
            sec = 0
            for p in length.split(":"):
                sec = sec * 60 + int(p)
        mv = re.search(r"([\d,]+)", views or "")
        runs = (v.get("ownerText") or {}).get("runs") or [{}]
        vids.append({
            "id": vid, "rank": i, "title": _yt_text(v.get("title")),
            "channel": _yt_text(v.get("ownerText")),
            "channel_id": ((runs[0].get("navigationEndpoint") or {})
                           .get("browseEndpoint", {}).get("browseId")),
            "live": live, "sec": sec, "length": length or None,
            "views": int(mv.group(1).replace(",", "")) if mv else 0,
            "published": _yt_text(v.get("publishedTimeText")) or None,
            "url": f"https://www.youtube.com/watch?v={vid}&autoplay=1"})
    return {"videos": vids,
            "channels": [{"id": c.get("channelId"),
                          "title": _yt_text(c.get("title")),
                          "url": f"https://www.youtube.com/channel/{c.get('channelId')}"}
                         for c in chans if c.get("channelId")]}


_NOT_THE_SONG = ("歌ってみた", "弾いてみた", "叩いてみた", "踊ってみた", "カラオケ",
                 "切り抜き", "カバー", "cover", "mad", "amv", "テレビcm", "反応",
                 "リアクション", "解説", "ランキング", "ピアノ", "オルゴール")
_OTHER_VER = ("ライブ", "live", "アコースティック", "acoustic", "remix",
              "リミックス", "セルフカバー", "再録", "弾き語り", "unplugged")
_OFFICIAL = ("【公式】", "公式", "official", "オフィシャル", "mv",
             "music video", "ミュージックビデオ")


def _tier(v, query):
    """0=公式/Topic、1=素の音源らしい、2=別の版、3=曲そのものではない。"""
    t, ch, q = _norm(v["title"]), v["channel"] or "", _norm(query)
    asked = any(_norm(w) in q for w in ("ライブ", "live", "アコースティック", "remix"))
    if any(_norm(w) in t for w in _NOT_THE_SONG if _norm(w) not in q):
        return 3
    long_ok = any(w in q for w in ("bgm", "作業用", "メドレー", "1時間", "ループ",
                                   "アルバム", "ベスト"))
    if v["sec"] is not None and (v["sec"] < 90 or (v["sec"] > 900 and not long_ok)):
        return 3
    official = (ch.endswith(" - Topic") or ch.endswith("トピック")
                or any(w in v["title"].lower() for w in _OFFICIAL))
    other = any(_norm(w) in t for w in _OTHER_VER)
    if asked:                      # 名指しされた版が本命です
        return 0 if other else 1
    return 2 if other else (0 if official else 1)


def youtube_music(query):
    r = youtube_search(query)
    if not r or not r["videos"]:
        return None, [], "検索できませんでした"
    tokens = [t for t in re.split(r"\s+", query.strip()) if t
              and _norm(t) not in {_norm(w) for w in _OTHER_VER + _NOT_THE_SONG}]
    song = _norm(tokens[-1]) if tokens else ""
    vids = r["videos"][:15]
    for v in vids:
        v["tier"] = _tier(v, query)
        v["song_match"] = bool(song) and song in _norm(v["title"])
        # 検索順位は再生数より軽く。転載が公式より上に来ることがあります
        v["score"] = -v["tier"] * 1000 + min(v["views"], 50_000_000) / 1_000_000 \
            - v["rank"] * 0.5
    hit = sorted([v for v in vids if v["song_match"]], key=lambda v: -v["score"])
    if not hit:
        return None, sorted(vids, key=lambda v: -v["score"])[:3], \
            "曲名が題名に入った動画がありません"
    if hit[0]["tier"] <= 1:
        return hit[0], hit[:3], "公式" if hit[0]["tier"] == 0 else "素の音源らしい先頭"
    return None, hit[:3], "ライブ版やカバーしか見つかりません"


def youtube_channel_live(channel_id, timeout=8):
    """今やっているライブだけを返します。

    /live は配信予定もライブのように返してくるので、放送の詳細の
    isLiveNow で判定します。予定は予定として別に返します。
    """
    try:
        html = _fetch(f"https://www.youtube.com/channel/{channel_id}/live", timeout)
    except Exception:
        return None
    c = re.search(r'<link rel="canonical" href="https://www\.youtube\.com/watch\?v=([\w-]{11})"',
                  html)
    if not c:
        return None
    try:
        html = _fetch(f"https://www.youtube.com/watch?v={c.group(1)}", timeout)
    except Exception:
        return None
    m = re.search(r'"liveBroadcastDetails":\{"isLiveNow":(true|false)'
                  r'(?:,"startTimestamp":"([^"]+)")?', html)
    t = re.search(r"<title>([^<]+) - YouTube</title>", html)
    if not m:
        return None
    return {"id": c.group(1), "title": (t.group(1) if t else "").strip(),
            "live_now": m.group(1) == "true", "starts_at": m.group(2),
            "url": f"https://www.youtube.com/watch?v={c.group(1)}&autoplay=1"}


def youtube_channel(query):
    r = youtube_search(query)
    if not r:
        return None, [], "検索できませんでした"
    chan = (r["channels"] or [None])[0]
    q = _norm(query)
    live = next((v for v in r["videos"] if v["live"] and
                 (q in _norm(v["title"]) or q in _norm(v["channel"])
                  or (chan and v.get("channel_id") == chan["id"]))), None)
    upcoming = None
    if not live and chan:
        got = youtube_channel_live(chan["id"])
        if got and got["live_now"]:
            live = {**got, "channel": chan["title"], "live": True}
        elif got:
            upcoming = got
    if live:
        return live, [], "ライブ配信中"
    cands = []
    archive = next((v for v in r["videos"]
                    if q in _norm(v["title"]) and (v["sec"] or 0) >= 1800), None)
    if archive:
        cands.append({**archive, "why": "直近の配信アーカイブ"})
    latest = next((v for v in r["videos"]
                   if (not chan or v.get("channel_id") == chan["id"])
                   and v["id"] != (archive or {}).get("id")), None)
    if latest:
        cands.append({**latest, "why": "チャンネルの最新"})
    if chan:
        cands.append({"id": "chan:" + chan["id"],
                      "title": chan["title"] + " のチャンネルページ",
                      "channel": chan["title"], "url": chan["url"],
                      "why": "チャンネルページ"})
    if not cands:
        cands = [{**v, "why": "検索の先頭"} for v in r["videos"][:3]]
    note = "今ライブはやっていません"
    if upcoming and upcoming.get("starts_at"):
        note += (f"（次の配信予定は {upcoming['starts_at'][:16].replace('T', ' ')} UTC"
                 f"「{upcoming['title']}」）")
    return None, cands[:3], note


def _yt_ask(verb, query, cands, reason, args, opt):
    c = []
    for v in cands[:3]:
        bits = [v.get("why"), v.get("channel"), v.get("length"), v.get("published")]
        c.append({"id": "yt:" + v["id"], "label": v["title"],
                  "detail": " / ".join(b for b in bits if b) or None,
                  "rerun": call_line(verb, args, opt, {"id": "yt:" + v["id"]})})
    labels = "、".join(f"{i + 1}つ目が「{x['label']}」"
                       + (f"（{x['detail']}）" if x.get("detail") else "")
                       for i, x in enumerate(c))
    return fail(verb, "ambiguous", f"{query}: {reason}",
                say=f"{reason}。{labels}。どれにしますか。" if c else f"{reason}。",
                hint=("何を再生するか自体が分からないので、勝手に選ばず1回聞く。"
                      "文脈で決めたことにしない。選ばれたらその rerun を実行"),
                transport="local",
                data={"query": query, "source": "youtube", "choice": "one_off",
                      "reason": reason, "candidates": c})

# ------------------------------------------------------------------- 計画
def browser_target(led, d):
    key = (d.get("browser") or {}).get("app")
    if not key:
        return None
    e = (led.get("apps") or {}).get(key) or \
        ((led.get("candidates") or {}).get("apps") or {}).get(key) or {}
    return e.get("target")


def app_step(led, key, entry, opt, alias_used=None, promote=False):
    e = entry or {}
    rect, warn = monitor_rect(led, opt.get("monitor") or e.get("monitor"))
    # 頼まれて開くアプリは、Muse の作業ウィンドウではありません。出し先が
    # 決まっていなければ、ふだん出る場所にそのまま出します。
    return step("app.open", "app.open",
                {"app_id_in_ledger": key, "label": e.get("label") or key,
                 "target": e.get("target"), "process": e.get("process"),
                 "monitor_rect": rect, "new": bool(opt.get("new")),
                 "wait_sec": 8},
                degraded=[warn],
                meta={"app_key": key, "app_entry": e, "alias_used": alias_used,
                      "promote": promote, "label": e.get("label") or key})


def plan(led, verb, args, opt, depth=0):
    """("pc"|"local"|"mixed"|"error", 中身) を返します。ここでは何も送りません。"""
    text = " ".join(args).strip()
    overrides = []
    if opt.get("scene"):
        key, hits = L.find(led.get("scenes"), opt["scene"])
        if not key and len(hits) > 1:
            return "error", ambiguous(
                verb, opt["scene"],
                [{"id": k, "label": (led["scenes"][k] or {}).get("label") or k,
                  "rerun": call_line(verb, args, opt, {"scene": k})} for k in hits],
                "scenes")
        if not key:
            return "error", fail(verb, "not_found",
                                 f"場面 {opt['scene']} が台帳にありません",
                                 say=f"{opt['scene']} という場面はまだ覚えていません。",
                                 transport="local")
        overrides.append((led["scenes"][key] or {}).get("defaults") or {})
    overrides += list(opt.get("_overrides") or [])
    d = L.effective_defaults(led, overrides)
    if verb in ("media.stop", "media.pause", "media.resume", "media.next",
                "media.prev", "media.now", "window.list", "volume.get",
                "call.end"):
        return "pc", [step(verb, verb)]
    if verb == "status":
        return "pc", [step(verb, "status", {"fresh": True})]
    if verb == "inventory.collect":
        return "pc", [step(verb, "inventory.collect", {}, meta={"ingest": True})]
    if verb == "media.seek":
        m = re.fullmatch(r"([+-]?)(\d+(?:\.\d+)?)", text.replace("秒", ""))
        if not m:
            return "error", fail(verb, "bad_args", "media.seek <秒|+秒|-秒>",
                                 say="どこまで送りますか。", transport="local")
        n = float(m.group(2))
        a = ({"delta_sec": -n if m.group(1) == "-" else n} if m.group(1)
             else {"sec": n})
        return "pc", [step(verb, verb, a)]
    if verb in ("window.focus", "window.close"):
        if not text:
            return "error", fail(verb, "bad_args", "題名の一部か pid が要ります",
                                 say="どのウィンドウですか。", transport="local")
        if verb == "window.close" and not opt.get("yes"):
            # 未保存の作業が消えるかもしれないので、聞くのは手順書側の決まりです。
            # アプリは頼まれれば閉じます。
            return "error", fail(
                verb, "needs_confirm", "閉じる前に確認が要ります",
                say=f"「{text}」を閉じていいですか。未保存のものがあれば保存の確認が出ます。",
                hint=("本人が閉じると言ったら rerun を実行。--force は保存の確認も"
                      "飛ばすので明示のときだけ"),
                transport="local",
                data={"query": text, "source": "window", "choice": "one_off",
                      "candidates": [{"id": text, "label": f"{text} を閉じる",
                                      "rerun": call_line(verb, args, opt,
                                                         {"yes": True})}]})
        a = {"pid": int(text)} if text.isdigit() else {"title_contains": text}
        if verb == "window.close":
            a["force"] = bool(opt.get("force"))
        return "pc", [step(verb, verb, a, meta={"query": text})]
    if verb == "media.play":
        return _plan_media_play(led, d, verb, args, opt, text)
    if verb in ("volume.set", "volume.up", "volume.down", "volume.mute"):
        return _plan_volume(led, d, verb, args, opt, text)
    if verb == "app.open":
        return _plan_app(led, verb, args, opt, text)
    if verb == "url.open":
        return _plan_url(led, d, verb, args, opt, text)
    if verb == "memo.add":
        if not text:
            return "error", fail(verb, "bad_args", "メモの中身がありません",
                                 say="何をメモしますか。", transport="local")
        if (opt.get("where") or d["memo"].get("where")) == "pc":
            if not d["memo"].get("pc_path"):
                return "error", no_default(
                    verb, "defaults.memo.pc_path",
                    "PCのどのファイルにメモを追記しますか",
                    say="PC側のメモの置き場がまだ決まっていません。",
                    save_template=(f"{call_line('default.set', ['defaults.memo.pc_path', '<パス>'])}"
                                   f" && {call_line(verb, args, opt)}"))
            return "pc", [step(verb, "memo.add",
                               {"path": d["memo"]["pc_path"], "text": text})]
        return "local", ("memo", text)
    if verb == "weather":
        return "local", ("weather", text or "今日")
    if verb == "context":
        return "local", ("context", None)
    if verb == "custom.list":
        return "local", ("custom.list", None)
    if is_custom(verb):
        return "local", ("custom", {"verb": verb, "args": args, "opt": opt})
    if verb in ("routine.run", "shortcut.run"):
        return _plan_bundle(led, verb, args, opt, text, depth)
    if verb in LOCAL_VERBS:
        return "local", (verb, {"args": args, "opt": opt})
    return "error", fail(verb, "unknown_verb", f"知らない動詞です: {verb}",
                         hint="do.py --help", transport="local")


def _plan_media_play(led, d, verb, args, opt, text):
    grp = opt.get("kind") if opt.get("kind") in ("music", "video") else "music"
    what = "音楽" if grp == "music" else "動画"
    explicit = None
    if opt.get("service"):
        try:
            explicit = L.normalize_value(led, f"defaults.{grp}.service", opt["service"])
        except ValueError as e:
            return "error", fail(verb, "bad_args", str(e), transport="local")
    if d[grp].get("enabled") is False and not explicit and not opt.get("force"):
        r = envelope(verb, say=f"この場面では{what}を出さない決まりなので、出していません。",
                     transport="local", data={"suppressed": grp})
        r["status"] = "suppressed"
        return "error", r
    if not text and not d[grp].get("usual"):
        return "error", fail(
            verb, "need_query", f"{what}の検索語が無く、いつもの再生先も未決定です",
            say="何をかけますか。" if grp == "music" else "何の動画を出しますか。",
            hint=("検索語を1回だけ聞く。勝手に選ばない。止まっている再生を"
                  "戻すだけなら media.resume"),
            transport="local")
    svc_key = explicit or d[grp]["service"]
    if not svc_key:
        return "error", no_default(
            verb, f"defaults.{grp}.service",
            f"{what}はいつも何で{'聞きます' if grp == 'music' else '見ます'}か",
            say=(f"{what}を何で再生するか、まだ決めてもらっていません。"
                 "サービス名を言ってもらえますか。"),
            candidates=service_candidates(led, grp, verb, args, opt))
    svc = (led.get("services") or {}).get(svc_key) or L.KNOWN_SERVICES.get(svc_key) or {}
    picked, url = None, None
    # 選んだものの確かさ。公式・ライブ配信中・本人に選んでもらったもの・
    # いつもの再生先は明確な一致で、成功時は「〇〇をかけました。」だけで
    # 済む。公式が無くて素の音源らしい先頭を取った回、頼んだ言葉が題名に
    # 無い検索の先頭を取った回、検索結果までしか開けなかった回は、本人が
    # 取り違えに気づく必要があるので一言添え、その回は call.end も叩かない。
    # ライブ版やカバーしか無い回はそもそも自動で選ばずに聞き返している
    pick = {"why": None, "title": None, "channel": None, "uncertain": None}
    if text:
        if not svc.get("search_url"):
            return "error", fail(verb, "bad_args",
                                 f"{svc_key} の検索 URL が台帳にありません",
                                 transport="local")
        url = svc["search_url"].format(q=urllib.parse.quote(text))
        if str(opt.get("id") or "").startswith("yt:"):
            vid = opt["id"][3:]
            url = (f"https://www.youtube.com/channel/{vid[5:]}"
                   if vid.startswith("chan:")
                   else f"https://www.youtube.com/watch?v={vid}&autoplay=1")
            picked = "選んでもらったもの"
            pick["why"] = "選んでもらったもの"
        elif svc_key == "youtube" and (opt.get("resolve") or not
                                       (opt.get("dry_run") or opt.get("no_resolve"))):
            if grp == "video" and opt.get("channel"):
                hit, cands, why = youtube_channel(text)
            elif grp == "music":
                hit, cands, why = youtube_music(text)
            else:
                r = youtube_search(text)
                hit = r["videos"][0] if r and r["videos"] else None
                cands, why = [], "検索の先頭"
            if hit:
                url = hit["url"]
                picked = f"{hit['title']}（{hit.get('channel') or ''} / {why}）"
                pick.update(why=why, title=hit["title"], channel=hit.get("channel"),
                            uncertain=("not_official" if why == "素の音源らしい先頭"
                                       else "search_head" if why == "検索の先頭"
                                       and _norm(text) not in _norm(hit["title"])
                                       else None))
            elif cands:
                return "error", _yt_ask(verb, text, cands, why, args, opt)
    else:
        usual = d[grp]["usual"]
        url = (usual if str(usual).startswith("http")
               else svc["search_url"].format(q=urllib.parse.quote(str(usual))))
        picked = "いつもの再生先"
        pick["why"] = "いつもの再生先"
    rect, warn = monitor_rect(led, opt.get("monitor") or d[grp].get("monitor"))
    steps = []
    if grp == "music" and d["music"].get("volume") is not None:
        steps.append(step("volume.set", "volume.set",
                          {"value": int(d["music"]["volume"])}))
    steps.append(step(
        verb, "url.open",
        {"url": url, "monitor_rect": rect, "browser_target": browser_target(led, d),
         "new_window": True, "wait_sec": 5},
        degraded=[warn, None if picked else
                  "search_page: 検索結果を開くところまでで、再生が始まったかは分かりません"],
        meta={"picked": picked, "pick": pick, "request": text or None,
              "report_needed": bool(pick["uncertain"]) or not picked,
              "service": svc_key, "group": grp, "url": url}))
    return "pc", steps


def _plan_volume(led, d, verb, args, opt, text):
    if verb != "volume.set":
        n = int(d["volume"].get("step") or 10)
        return "pc", [step(verb, verb,
                           {"step": n} if verb in ("volume.up", "volume.down") else {})]
    field = None
    if text in ("いつもの", "普通", "ふつう", "normal"):
        v, field = d["volume"]["normal"], "defaults.volume.normal"
    elif text in ("小さめ", "ちいさめ", "静か", "quiet"):
        v, field = d["volume"]["quiet"], "defaults.volume.quiet"
    else:
        m = re.search(r"\d+", text)
        v = int(m.group()) if m else None
    if v is None and field:
        return "error", no_default(
            verb, field, f"「{text}」は何%にしますか",
            say=f"「{text}」が何%か、まだ決めてもらっていません。何%にしますか。",
            save_template=(f"{call_line('default.set', [field, '<数値>'])}"
                           f" && {call_line(verb, args, opt)}"))
    if v is None:
        return "error", fail(verb, "bad_args", f"音量 {text} を数値にできません",
                             say="音量は何%にしますか。", transport="local")
    return "pc", [step(verb, verb, {"value": max(0, min(100, int(v)))})]


def _plan_app(led, verb, args, opt, text):
    cid = opt.get("id")
    if not text and not cid:
        return "error", fail(verb, "bad_args", "アプリ名がありません",
                             say="何を開きますか。", transport="local")
    if cid:
        cand = cid.startswith("cand:")
        pool = (((led.get("candidates") or {}).get("apps") if cand else led.get("apps"))
                or {})
        key = cid.split(":", 1)[1] if ":" in cid else cid
        if key not in pool:
            return "error", fail(verb, "not_found",
                                 f"id {cid} が台帳にありません（古い候補かもしれません）",
                                 transport="local")
        entry, promote = pool[key], cand
    else:
        key, hits = L.find(led.get("apps"), text)
        if not key and len(hits) > 1:
            return "error", ambiguous(
                verb, text, entry_candidates(verb, args, opt, led.get("apps"), hits),
                "apps")
        promote = False
        if key:
            entry = led["apps"][key]
        else:
            pool = (led.get("candidates") or {}).get("apps") or {}
            key, hits = L.find(pool, text)
            if not key and len(hits) > 1:
                return "error", ambiguous(
                    verb, text, entry_candidates(verb, args, opt, pool, hits, "cand:"),
                    "candidates.apps",
                    hint="棚卸しで複数に当たります。候補を添えて1回だけ聞いてください")
            promote = bool(key)
            entry = pool.get(key) if key else None
    if not entry:
        # 台帳にも棚卸しにも無いものは、アプリがスタートメニュー等を探します。
        # 1つに決まれば開いて resolved_entry を返し、割れれば候補を返します。
        # どちらでも、次からは台帳で済むようにここで覚えます。
        rect, warn = monitor_rect(led, opt.get("monitor"))
        return "pc", [step(verb, "app.open",
                           {"query": text, "monitor_rect": rect,
                            "new": bool(opt.get("new")), "wait_sec": 8},
                           degraded=[warn],
                           meta={"query": text, "alias_used": text,
                                 "args": args, "opt": opt})]
    steps = [app_step(led, key, entry, opt, alias_used=text or None, promote=promote)]
    for other in entry.get("also") or []:      # 一緒に開くもの
        e2 = (led.get("apps") or {}).get(other)
        if e2:
            steps.append(app_step(led, other, e2, {**opt, "monitor": None}))
        else:
            steps[0]["degraded"].append(f"also: {other} が台帳に無いので開いていません")
    return "pc", steps


def _plan_url(led, d, verb, args, opt, text):
    if not text and not opt.get("id"):
        return "error", fail(verb, "bad_args", "開くものがありません",
                             say="何を開きますか。", transport="local")
    url, mon, label = text, opt.get("monitor"), None
    if opt.get("id") or not text.startswith(("http://", "https://")):
        if opt.get("id"):
            key, hits = (opt["id"] if opt["id"] in (led.get("links") or {}) else None), []
        else:
            key, hits = L.find(led.get("links"), text)
        if not key and len(hits) > 1:
            return "error", ambiguous(
                verb, text, entry_candidates(verb, args, opt, led.get("links"), hits),
                "links")
        if not key:
            return "error", fail(
                verb, "not_found", f"リンク集に {opt.get('id') or text} がありません",
                say=f"{text} はまだ覚えていません。URLを教えてもらえたら覚えます。",
                hint=call_line("link.save", ["<id>", "<URL>"]) + " で覚えられます",
                transport="local")
        url = led["links"][key]["url"]
        label = led["links"][key].get("label") or text
        mon = mon or led["links"][key].get("monitor")
    rect, warn = monitor_rect(led, mon or d["browser"].get("monitor"))
    return "pc", [step(verb, "url.open",
                       {"url": url, "monitor_rect": rect,
                        "browser_target": browser_target(led, d),
                        "new_window": d["browser"].get("new_window") is not False,
                        "wait_sec": 5},
                       degraded=[warn], meta={"url": url, "label": label, "request": label})]


def _plan_bundle(led, verb, args, opt, text, depth):
    if depth > 3:
        return "error", fail(verb, "bad_args", "ルーチンが深く入りすぎています",
                             transport="local")
    routine_defaults = {}
    if verb == "routine.run":
        key, hits = ((opt["id"], []) if opt.get("id") in (led.get("routines") or {})
                     else L.find(led.get("routines"), text))
        if not key and len(hits) > 1:
            return "error", ambiguous(
                verb, text,
                entry_candidates(verb, args, opt, led.get("routines"), hits), "routines")
        if not key:
            return "error", fail(verb, "not_found", f"ルーチン {text} がありません",
                                 say=f"{text} という流れはまだ覚えていません。",
                                 transport="local")
        steps = led["routines"][key].get("steps") or []
        routine_defaults = led["routines"][key].get("defaults") or {}
    else:
        def names(x):
            return [x.get("name", "")] + (x.get("phrases") or [])
        found = [x for x in led.get("shortcuts") or []
                 if x.get("name") == opt.get("id")
                 or (not opt.get("id") and L.norm(text) in [L.norm(n) for n in names(x)])]
        if not found and not opt.get("id") and text:
            found = [x for x in led.get("shortcuts") or []
                     if any(L.norm(text) in L.norm(n) or L.norm(n) in L.norm(text)
                            for n in names(x) if n)]
        if len(found) > 1:
            return "error", ambiguous(
                verb, text,
                [{"id": x["name"], "label": x["name"],
                  "rerun": call_line(verb, args, opt, {"id": x["name"]}),
                  **({"detail": x["note"]} if x.get("note") else {})} for x in found],
                "shortcuts")
        if not found:
            return "error", fail(
                verb, "not_found", f"ショートカット {text} がありません",
                say=f"{text} のやり方はまだ覚えていません。",
                hint=(call_line("shortcut.save", ["<名前>"])
                      + ' --phrase "<言い方>" --step "<動詞 引数>" で覚えられます'),
                transport="local")
        steps = found[0].get("steps") or []
    return _plan_steps(led, steps, opt, routine_defaults, depth)


def _plan_steps(led, steps, opt, routine_defaults=None, depth=0):
    pc, local = [], []
    for st in steps:
        # 優先順位: 呼び出しの明示指定 > 手順の指定 > ルーチン > 場面 > 既定値
        step_opt = {**(st.get("options") or {}),
                    **{k: opt[k] for k in ("monitor", "service", "where", "scene",
                                           "dry_run", "no_resolve", "_in_custom") if opt.get(k)},
                    "_overrides": list(opt.get("_overrides") or []) + [routine_defaults or {}]}
        kind, body = plan(led, st["verb"], [str(x) for x in st.get("args") or []],
                          step_opt, depth + 1)
        if kind == "error":
            return "error", body
        if kind == "pc":
            pc.extend(body)
        elif kind == "mixed":
            pc.extend(body[0])
            local.extend(body[1])
        else:
            local.append(body)
    return ("mixed", (pc, local)) if local else ("pc", pc)


# ----------------------------------------------------------------- 手元の分
WMO = {0: "快晴", 1: "晴れ", 2: "晴れ時々くもり", 3: "くもり", 45: "霧",
       48: "霧氷", 51: "霧雨", 53: "霧雨", 55: "霧雨", 56: "凍る霧雨",
       57: "凍る霧雨", 61: "小雨", 63: "雨", 65: "強い雨", 66: "凍る雨",
       67: "凍る雨", 71: "小雪", 73: "雪", 75: "大雪", 77: "雪粒",
       80: "にわか雨", 81: "にわか雨", 82: "激しいにわか雨", 85: "にわか雪",
       86: "にわか雪", 95: "雷雨", 96: "雹を伴う雷雨", 99: "雹を伴う雷雨"}


def weather(led, when="今日", fetch=True):
    w = (led.get("defaults") or {}).get("weather") or {}
    if w.get("latitude") is None or w.get("longitude") is None:
        return no_default(
            "weather", "defaults.weather.place", "天気はどの地点のものが要りますか",
            say="天気の地点がまだ決まっていません。どのあたりですか。",
            save_template=(call_line("weather.set-place", ["<地点>"])
                           + " --latitude <緯度> --longitude <経度> --timezone <TZ>"))
    idx = {"今日": 0, "明日": 1, "明後日": 2, "あさって": 2}.get(when, 0)
    os.makedirs(CACHE, exist_ok=True)
    cache = os.path.join(CACHE, "weather.json")
    data, age, degraded = None, None, []
    if os.path.exists(cache):
        age = time.time() - os.path.getmtime(cache)
        try:
            data = json.load(open(cache, encoding="utf-8"))
            if data.get("_place") != [w["latitude"], w["longitude"]]:
                data, age = None, None
        except Exception:
            data = None
    if fetch and (data is None or (age or 0) > 1800):
        q = urllib.parse.urlencode({
            "latitude": w["latitude"], "longitude": w["longitude"],
            "current": ("temperature_2m,apparent_temperature,precipitation,"
                        "weather_code,wind_speed_10m"),
            "daily": ("weather_code,temperature_2m_max,temperature_2m_min,"
                      "precipitation_probability_max"),
            "timezone": w.get("timezone") or "auto", "forecast_days": 3})
        try:
            fresh = json.loads(_fetch(f"https://api.open-meteo.com/v1/forecast?{q}", 10))
            fresh["_place"] = [w["latitude"], w["longitude"]]
            json.dump(fresh, open(cache, "w", encoding="utf-8"))
            data, age = fresh, 0
        except Exception:
            if data is None:
                return fail("weather", "timeout", "天気を取りに行けませんでした",
                            say="天気を取りに行けませんでした。少ししてからもう一度どうぞ。",
                            transport="local")
            degraded.append("stale_cache")
    daily = data.get("daily") or {}

    def at(k, i):
        v = daily.get(k) or []
        return v[i] if i < len(v) else None

    days = [{"date": at("time", i), "code": at("weather_code", i),
             "text": WMO.get(at("weather_code", i), "不明"),
             "max": at("temperature_2m_max", i), "min": at("temperature_2m_min", i),
             "rain_probability": at("precipitation_probability_max", i)}
            for i in range(len(daily.get("time") or []))]
    day = days[idx] if idx < len(days) else {}
    say = (f"{when}の{w.get('place') or ''}は{day.get('text', '不明')}で、"
           f"{day.get('min')}度から{day.get('max')}度、"
           f"雨の確率は{day.get('rain_probability')}%です。")
    return envelope("weather", say=say, transport="local", degraded=degraded,
                    data={"place": w.get("place"), "when": when, "day": day,
                          "days": days, "current": data.get("current"),
                          "cache_age_sec": int(age or 0), "source": "Open-Meteo"})


def _steps_from(opt):
    out = []
    for raw in opt.get("steps") or []:
        parts = shlex.split(raw)
        if not parts or not (parts[0] in STEP_VERBS or is_custom(parts[0])):
            raise ValueError(f"--step の動詞が使えません: {raw}"
                             f"（使えるのは {sorted(STEP_VERBS)} と custom.<名前>）")
        a, o = parse_for(parts[0], parts[1:])
        out.append({"verb": parts[0], "args": a,
                    "options": {k: v for k, v in o.items() if k != "dry_run"}})
    return out


def _field_value(args):
    if len(args) < 2:
        raise ValueError("項目と値が要ります（例: default.set 音楽 Spotify）")
    field = L.resolve_field(args[0])
    if not field:
        raise ValueError(f"項目 {args[0]} を知りません")
    return field, " ".join(args[1:])


def _wait_sync(r):
    """待ちの倍率は台帳だけ変えても効きません。無音判定が読むファイルは
    PC にしか無いので、置き直す1行を一緒に返します。"""
    if (r or {}).get("field") != "defaults.voice.wait_scale" or not r.get("changed"):
        return {}
    return {"sync": call_line("voice.wait", ["sync"]),
            "note": "台帳は変えましたが、PCへはまだ置いていません。sync を実行すると効きます"}


def do_local(led, name, payload, path):
    """手元で完結する分。台帳を変えたら (結果, True) を返します。"""
    if name == "memo":
        with open(os.path.join(HERE, "memos.jsonl"), "a", encoding="utf-8") as f:
            f.write(json.dumps({"at": L.now(), "text": payload},
                               ensure_ascii=False) + "\n")
        return envelope("memo.add", say="メモしました。",
                        transport="local", data={"text": payload}), False
    if name == "weather":
        return weather(led, payload), False
    if name == "context":
        return read_context(), False
    if name == "custom.list":
        return custom_list(), False
    if name == "custom":
        return run_custom(led, payload["verb"], payload["args"], payload["opt"], path), False
    args, opt, verb = payload["args"], payload["opt"], name
    try:
        if verb == "default.set":
            field, raw = _field_value(args)
            r = L.set_default(led, field, raw, source=opt.get("source") or "user",
                              verified=bool(opt.get("verified")))
            say = f"{r['label']}は{r['after_label']}にしました。"
            return envelope(verb, say=say, transport="local",
                            data={**r, "undo": call_line("default.undo"),
                                  **_wait_sync(r)}), r["changed"]
        if verb == "default.undo":
            r = L.undo_default(led, L.resolve_field(args[0]) if args else None)
            if not r:
                return fail(verb, "nothing_to_undo", "戻せる変更がありません",
                            say="戻す変更はありません。", transport="local"), False
            return envelope(verb, say=f"{r['label']}を{r['after_label']}に戻しました。",
                            transport="local", data={**r, **_wait_sync(r)}), True
        if verb == "default.trial-failed":
            field, raw = _field_value(args)
            r = L.record_trial_failure(led, field, raw, note=opt.get("note"))
            return envelope(verb, say=f"{r['value_label']}は動きませんでした。候補のまま残します。",
                            transport="local", data=r), True
        if verb in ("correction.note", "correction.decline"):
            field, raw = _field_value(args)
            fn = L.note_correction if verb.endswith("note") else L.decline_correction
            return envelope(verb, say="覚えました。", transport="local",
                            data=fn(led, field, raw)), True
        if verb == "weather.set-place":
            if not args or opt.get("latitude") is None or opt.get("longitude") is None:
                raise ValueError("weather.set-place <地点> --latitude <緯度> --longitude <経度>")
            L.put(led, "defaults.weather",
                  {"place": " ".join(args), "latitude": float(opt["latitude"]),
                   "longitude": float(opt["longitude"]),
                   "timezone": opt.get("timezone")})
            return envelope(verb, say=f"天気の地点は{' '.join(args)}にしました。",
                            transport="local", data=led["defaults"]["weather"]), True
        if verb == "scope.save":
            scope = led.setdefault("work_scope", L.template()["work_scope"])
            if opt.get("monitor"):
                scope["monitor"] = L.normalize_value(led, "work_scope.monitor",
                                                     opt["monitor"])
            for k in ("folder", "note"):
                if opt.get(k):
                    scope[k] = opt[k]
            for a in opt.get("allow") or []:
                proc, _, title = a.partition(":")
                entry = {"label": proc, "process": proc,
                          "title_contains": title or None}
                if entry not in scope["allowed_windows"]:
                    scope["allowed_windows"].append(entry)
            return envelope(verb, say="作業場所を覚えました。", transport="local",
                            data={"work_scope": scope}), True
        if verb == "app.save":
            return _save_app(led, args, opt)
        if verb == "app.list":
            return envelope(verb, say=f"台帳のアプリは{len(led.get('apps') or {})}件です。",
                            transport="local",
                            data={"apps": led.get("apps") or {},
                                  "candidates": len((led.get("candidates") or {})
                                                    .get("apps") or {})}), False
        if verb == "link.save":
            if len(args) < 2:
                raise ValueError("link.save <id> <URL> --alias <呼び方>")
            led.setdefault("links", {})[args[0]] = {
                "label": opt.get("label") or args[0], "url": args[1],
                "aliases": opt.get("aliases") or [],
                "monitor": opt.get("monitor"), "note": opt.get("note")}
            return envelope(verb, say="覚えました。", transport="local",
                            data={"id": args[0], "entry": led["links"][args[0]],
                                  "rerun": call_line("url.open", [args[0]])}), True
        if verb in ("shortcut.save", "routine.save"):
            if not args or not opt.get("steps"):
                raise ValueError(f"{verb} <名前> --step '<動詞 引数>' [--phrase '<言い方>']")
            steps = _steps_from(opt)
            if verb == "shortcut.save":
                entry = {"name": args[0], "phrases": opt.get("phrases") or [],
                         "steps": steps, "note": opt.get("note"),
                         "verified_at": L.now() if opt.get("verified") else None,
                         "saved_at": L.now()}
                led["shortcuts"] = [x for x in led.get("shortcuts") or []
                                    if x.get("name") != args[0]] + [entry]
                rerun = call_line("shortcut.run", [args[0]])
            else:
                entry = {"label": opt.get("label") or args[0],
                         "aliases": (opt.get("aliases") or []) + (opt.get("phrases") or []),
                         "steps": steps, "defaults": {},
                         "note": opt.get("note"), "saved_at": L.now()}
                led.setdefault("routines", {})[args[0]] = entry
                rerun = call_line("routine.run", [args[0]])
            return envelope(verb, say="覚えました。",
                            transport="local",
                            data={"entry": entry, "rerun": rerun}), True
        if verb == "scene.save":
            if not args:
                raise ValueError("scene.save <名前> --default 音楽を出すか=いいえ")
            defaults = {}
            for raw in opt.get("defaults") or []:
                k, _, v = raw.partition("=")
                field = L.resolve_field(k)
                if not field or not field.startswith("defaults."):
                    raise ValueError(f"既定値の項目 {k} を知りません")
                L.put(defaults, field[len("defaults."):],
                      L.normalize_value(led, field, v))
            led.setdefault("scenes", {})[args[0]] = {
                "label": opt.get("label") or args[0],
                "aliases": opt.get("aliases") or [], "defaults": defaults,
                "note": opt.get("note")}
            return envelope(verb, say="覚えました。",
                            transport="local",
                            data={"entry": led["scenes"][args[0]]}), True
    except (ValueError, KeyError) as e:
        return fail(verb, "bad_args", str(e), say=str(e), transport="local"), False
    return fail(verb, "unknown_verb", verb, transport="local"), False


def _save_app(led, args, opt):
    if not args:
        raise ValueError("app.save <id> --label <名前> --path <パス> --alias <呼び方>")
    target = ({"type": "uri", "uri": opt["uri"]} if opt.get("uri")
              else {"type": "aumid", "app_id": opt["app_id"]} if opt.get("app_id")
              else L._target_from({"path": opt.get("path"),
                                   "args": opt.get("arguments"),
                                   "working_dir": opt.get("working_dir")}))
    if not target:
        raise ValueError("--path、--uri、--app-id のどれかが要ります")
    old = (led.get("apps") or {}).get(args[0]) or {}
    led.setdefault("apps", {})[args[0]] = {
        "label": opt.get("label") or old.get("label") or args[0],
        "aliases": sorted(set((old.get("aliases") or []) + (opt.get("aliases") or []))),
        "target": target, "process": opt.get("process") or old.get("process"),
        "monitor": opt.get("monitor") or old.get("monitor"),
        "also": opt.get("also") or old.get("also") or [],
        "note": opt.get("note") or old.get("note"),
        "confirmed": True, "saved_at": L.now()}
    return envelope("app.save",
                    say=f"{led['apps'][args[0]]['label']}を台帳に入れました。",
                    transport="local",
                    data={"id": args[0], "entry": led["apps"][args[0]],
                          "rerun": call_line("app.open", [args[0]])}), True


# ------------------------------------------------- 本人が足したプログラム

# custom/<名前>.py を custom.<名前> という動詞として呼びます。do.py を
# 書き換えずに足せるので、配布物を更新しても消えません。書き方は
# custom/README.md です。PC を動かしたいときは、プログラムが steps で
# 既存の動詞を返し、送るのはこちらがやります。
def is_custom(verb):
    return verb.startswith("custom.") and verb != "custom.list"


def custom_path(verb):
    name = verb[len("custom."):]
    if not re.fullmatch(r"\w[\w-]*", name) or name.startswith("_"):
        return None
    p = os.path.join(CUSTOM_DIR, name + ".py")
    return p if os.path.isfile(p) else None


def custom_list():
    items = []
    for f in sorted(os.listdir(CUSTOM_DIR)) if os.path.isdir(CUSTOM_DIR) else []:
        verb = "custom." + f[:-3]
        if not f.endswith(".py") or not is_custom(verb) or not custom_path(verb):
            continue
        try:
            with open(os.path.join(CUSTOM_DIR, f), encoding="utf-8") as src:
                doc = ast.get_docstring(ast.parse(src.read())) or ""
        except (OSError, SyntaxError, ValueError) as e:
            doc = f"読めません: {type(e).__name__}"
        items.append({"verb": verb, "about": doc.strip()})
    return envelope("custom.list", transport="local", data={"custom": items},
                    say=(f"足してあるのは{len(items)}件です。" if items
                         else "足したものはまだありません。"))


def run_custom(led, verb, args, opt, path):
    script = custom_path(verb)
    if not script:
        return fail(verb, "not_found", f"custom に {verb[len('custom.'):]}.py がありません",
                    say="その機能はまだ足されていません。",
                    hint=call_line("custom.list") + " で一覧が出ます", transport="local")
    if opt.get("_in_custom"):
        return fail(verb, "bad_args", "custom の steps から custom は呼べません",
                    transport="local")
    if opt.get("dry_run"):
        return envelope(verb, say="プログラムは動かしていません。", transport="dry-run",
                        data={"script": script, "args": args})
    # 出力はパイプでなくファイルで受けます。裏で待ち続ける子を起こす
    # プログラム（アラームなど）が、出力を掴んだまま残っても固まりません
    with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
        try:
            code = subprocess.run(
                [sys.executable, script, *args], cwd=CUSTOM_DIR, stdin=subprocess.DEVNULL,
                stdout=out, stderr=err, timeout=CUSTOM_TIMEOUT,
                env={**os.environ, "PYTHONIOENCODING": "utf-8",
                     "WAKE_MUSE_DO": DO_PATH}).returncode
        except subprocess.TimeoutExpired:
            return fail(verb, "timeout", f"{CUSTOM_TIMEOUT}秒で終わらなかったので止めました",
                        say="時間がかかりすぎたので止めました。", transport="local")
        out.seek(0)
        err.seek(0)
        text = out.read().decode("utf-8", "replace").strip()
        errors = err.read().decode("utf-8", "replace").strip()
    if code != 0:
        return fail(verb, "app_error", errors[-500:] or f"終了コード {code}",
                    say="足したプログラムが失敗しました。", transport="local")
    try:
        got = json.loads(text)
    except ValueError:
        got = None
    if not isinstance(got, dict):
        got = {"say": text}          # ただの文字なら、そのまま返事にします
    say, data = str(got.get("say") or ""), got.get("data") or {}
    if got.get("ok") is False:
        return fail(verb, "custom_failed", say or "できませんでした", transport="local",
                    data={"custom": data})
    if not got.get("steps"):
        return envelope(verb, say=say or "できました。", transport="local",
                        data={"custom": data})
    try:
        steps = _steps_from({"steps": got["steps"]})
    except (ValueError, TypeError, AttributeError) as e:
        return fail(verb, "bad_args", str(e), say="足したプログラムの返し方が正しくありません。",
                    transport="local")
    kind, body = _plan_steps(led, steps, {**opt, "_in_custom": True})
    result = _execute(led, verb, kind, body, opt, path)
    result["data"]["custom"] = data
    # 全部通った回だけプログラムの返事を使い、転んだ回は転んだ理由を残します
    if result.get("ok") and say and not result.get("degraded") \
            and all(s.get("ok", True) for s in result["data"].get("steps") or []):
        result["say"] = say
    return result

# --------------------------------------------------------------------- 送信
def _base():
    base = os.environ.get("WAKE_MUSE_URL", "").rstrip("/")
    if not base.startswith("https://"):
        raise RuntimeError("WAKE_MUSE_URL が未設定か、https ではありません")
    return base


def _request(method, path, token=None, body=None):
    req = urllib.request.Request(_base() + path, method=method)
    if token:
        req.add_header("Authorization", token)
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, data=data, timeout=15) as res:
            payload = res.read()
            return json.loads(payload) if payload else {}
    except urllib.error.HTTPError as e:
        raise RuntimeError(f"{method} {path} -> {e.code}: "
                           f"{e.read().decode(errors='replace')[:300]}")


def _auth():
    email, password = os.environ.get("WAKE_MUSE_EMAIL"), os.environ.get("WAKE_MUSE_PASSWORD")
    if not email or not password:
        raise RuntimeError("WAKE_MUSE_EMAIL と WAKE_MUSE_PASSWORD が要ります")
    return _request("POST", "/api/collections/muse_users/auth-with-password",
                    body={"identity": email, "password": password})["token"]


def read_context():
    """合言葉の瞬間にアプリが muse_session へ書いた状態を読みます。"""
    try:
        items = _request("GET", "/api/collections/muse_session/records?perPage=1",
                         _auth()).get("items", [])
    except Exception as e:
        return fail("context", "timeout", str(e),
                    say="中継に届きませんでした。アプリが起動しているか見てください。",
                    transport="relay")
    if not items:
        return fail("context", "not_found", "ハートビートがありません",
                    say="アプリのハートビートがありません。", transport="relay")
    s, ctx = items[0], items[0].get("context_json")
    if isinstance(ctx, str):
        try:
            ctx = json.loads(ctx)
        except Exception:
            ctx = None
    return envelope("context", say=s.get("context_line") or "状態の1行はありません。",
                    transport="relay",
                    data={"context": ctx, "context_at": s.get("context_at"),
                          "context_line": s.get("context_line"),
                          "heartbeat_at": s.get("heartbeat_at"),
                          "permission_level": s.get("permission_level")},
                    degraded=[] if ctx else ["context: context_json が無いか読めません"])


def payload_for(steps, verb, opt=None):
    meta = {"lane": "verb", "priority": 200 if verb in URGENT else 100,
            "max_concurrent": 4, "timeout_sec": 30,
            "queue_timeout_sec": 20, "valid_for_sec": 90,
            # 本人に伝える分・聞く分が残っている回。Muse はこの回は
            # call.end を叩かない（伝える・聞くが済んでから自分で叩く）。
            # その場だけの指定は、あとで既定を変えるか聞くことがあるので
            # ここに入れる
            "report_needed": bool((opt or {}).get("one_off"))
            or any(s["meta"].get("report_needed") for s in steps)}
    if len(steps) == 1:
        return {**steps[0]["call"], "id": uuid.uuid4().hex, "meta": meta}
    return {"steps": [s["call"] for s in steps], "id": uuid.uuid4().hex, "meta": meta}


def _results(record):
    """アプリの結果を取り出します。置き場所の揺れはここで吸収します。"""
    raw = record.get("result") or record.get("stdout") or ""
    if isinstance(raw, str):
        try:
            raw = json.loads(raw)
        except Exception:
            raw = {}
    if isinstance(raw, dict) and "verb_result" in raw:
        raw = raw["verb_result"]
    if isinstance(raw, dict) and isinstance(raw.get("steps"), list):
        return raw["steps"]
    if isinstance(raw, list):
        return raw
    return [raw] if isinstance(raw, dict) and ("ok" in raw or "data" in raw) else []


def _blocked_say(stderr):
    """blocked の読み上げ。範囲で断られた回に、トグルや権限レベルの
    案内をすると見当違いになるので、理由の頭で文を分ける。詳しい理由と
    今許可されている範囲は error.message 側に残る。"""
    if str(stderr or "").lstrip().startswith("scope_denied"):
        return ("「触ってよい範囲」の外だったので、実行していません。"
                "設定の「触ってよい範囲」で変えられます。範囲を広げますか。")
    return "アプリ側で止められました。PC操作のトグルと権限レベルを見てください。"


def send(verb, steps, opt):
    payload = payload_for(steps, verb, opt)
    if opt.get("dry_run"):
        return envelope(verb, say="送る中身だけ出しました。PCには送っていません。",
                        transport="dry-run",
                        data={"kind": "verb", "payload": payload,
                              "steps": [s["call"] for s in steps]},
                        degraded=[d for s in steps for d in s["degraded"]])
    t0 = time.time()
    try:
        token = _auth()
        record = _request("POST", "/api/collections/muse_commands/records", token,
                          {"kind": "verb", "status": "pending", "command": "verb",
                           "payload": json.dumps(payload, ensure_ascii=False),
                           "purpose": f"voice {verb}", "elevate": False})
    except Exception as e:
        return fail(verb, "timeout", str(e),
                    say="中継に届きませんでした。アプリが起動していて、PC操作がオンか見てください。")
    rid, deadline = record["id"], t0 + float(opt.get("timeout") or 35)
    while time.time() < deadline:
        time.sleep(0.3)
        try:
            record = _request("GET", f"/api/collections/muse_commands/records/{rid}", token)
        except Exception:
            continue
        # queued は順番待ちで、まだ終わっていません
        if record.get("status") not in ("pending", "queued", "running"):
            break
    else:
        # 届かなかった命令が後でまとめて走る形が一番危ないので、消してから返します
        try:
            _request("DELETE", f"/api/collections/muse_commands/records/{rid}", token)
        except Exception:
            pass
        return fail(verb, "timeout", f"コマンド {rid} が {record.get('status')} のままです",
                    say=("PCが応答していません。同じ命令は送り直していないので、"
                         "様子を見てからもう一度どうぞ。"),
                    data={"command_id": rid})
    results = _results(record)
    if record.get("status") == "blocked" and not results:
        return fail(verb, "blocked", record.get("stderr") or "アプリに弾かれました",
                    say=_blocked_say(record.get("stderr")),
                    data={"command_id": rid, "stderr": record.get("stderr")})
    if not results:
        return fail(verb, "app_error",
                    record.get("stderr") or "動詞の結果が返ってきませんでした",
                    say="うまくいきませんでした。ログに残しておきます。",
                    data={"command_id": rid, "record_status": record.get("status")})
    return {"_results": results, "_ms": int((time.time() - t0) * 1000)}


def _open_failure_say(d, degraded, what="開きました"):
    """開く系で、済んだと言えない回の一言。済んだ回は None。

    窓を特定できて前面だと確かめられた回だけが成功で、そこは
    「〇〇しました。」だけで終わる。特定はできたが前に出せなかった回と、
    窓自体が見つからなかった回は、本人が言い直す材料になるので分ける。
    """
    if d.get("verified", True) is not False and "open_unverified" not in degraded:
        if d.get("identification") == "existing_match":
            return "前に出しました。開いた窓かどうかは分かりませんでした。"
        return None
    if d.get("window") or "foreground_denied" in degraded:
        return "開きましたが、前に出せませんでした。"
    return "開く操作はしましたが、窓が見つかりませんでした。"


def say_for(s, r):
    """読み上げ文。成功した回は「〇〇しました。」だけにする。

    〇〇は頼まれた用事の言い方で、画面から拾った題名ではない。窓の題名や
    検証の但し書きや状態の説明は入れない。用事が済んだことは画面で
    分かるし、命令で始まった通話はこの一言を言ってから Muse が
    call.end で閉じる。詳しく言うのは、
    できなかったときと、どれか分からず聞くときと、取り違えの可能性を
    本人が知る必要があるときだけだ。判断に使う構造化結果（特定した窓・
    前面・検証状態・候補）は data の側に全部残してある。

    情報系は答えそのものが用事なので、今までどおり答える。
    """
    d, verb = r.get("data") or {}, s["logical"]
    meta = s.get("meta") or {}
    degraded = r.get("degraded") or []
    if verb.startswith("media.") and verb != "media.play" and "result_unverified" in degraded:
        return "操作は送りましたが、効いたかは分かりませんでした。"
    if verb == "call.end":
        return "切りました。"
    if verb in ("media.stop", "media.pause"):
        return "止めました。"
    if verb == "media.resume":
        return "再生しました。"
    if verb == "media.next":
        return "次の曲にしました。"
    if verb == "media.prev":
        return "前の曲に戻しました。"
    if verb == "media.seek":
        return "送りました。"
    if verb == "media.now":
        sessions = d.get("sessions") or []
        cur = next((x for x in sessions if x.get("current")),
                   sessions[0] if sessions else None)
        return f"今は「{cur.get('title')}」です。" if cur else "何も鳴っていません。"
    if verb == "volume.get":
        v = d.get("volume")
        return f"音量は{v}%です。" if v is not None else "音量が取れませんでした。"
    if verb.startswith("volume."):
        if verb == "volume.mute":
            return "音を消しました。" if d.get("muted") else "音を戻しました。"
        if verb == "volume.up":
            return "音量を上げました。"
        if verb == "volume.down":
            return "音量を下げました。"
        v = d.get("volume_after", d.get("volume"))
        return f"音量を{v}%にしました。" if v is not None else "音量を変えました。"
    if verb == "app.open":
        label = meta.get("alias_used") or meta.get("query") or meta.get("label") or d.get("label")
        if d.get("already_running"):
            if d.get("verified", True) is False:
                return f"{label or 'アプリ'}は開いていましたが、前に出せませんでした。"
            return f"{label}を前に出しました。" if label else "前に出しました。"
        return _open_failure_say(d, degraded) or (
            f"{label}を開きました。" if label else "開きました。")
    if verb == "url.open":
        # 頼まれた呼び方だけを使う。URLそのものや画面の題名は読み上げない
        label = meta.get("label") or meta.get("request")
        return _open_failure_say(d, degraded) or (
            f"{label}を開きました。" if label else "開きました。")
    if verb == "media.play":
        failure = _open_failure_say(d, degraded)
        pick, request = meta.get("pick") or {}, meta.get("request")
        verb_word = "かけました" if meta.get("group") != "video" else "出しました"
        if not meta.get("picked"):
            return "検索結果まで開きました。再生はまだ始まっていません。"
        if pick.get("uncertain") == "not_official":
            who = f"（{pick['channel']}）" if pick.get("channel") else ""
            note = f"公式が見つからなかったので、「{pick.get('title')}」{who}を{verb_word}。"
            return note + ("ただ前に出せませんでした。" if failure else "")
        if pick.get("uncertain") == "search_head":
            note = f"検索の先頭の「{pick.get('title')}」を{verb_word}。"
            return note + ("ただ前に出せませんでした。" if failure else "")
        if failure:
            return failure
        return f"{request}を{verb_word}。" if request else f"{verb_word}。"
    if verb == "status":
        # 範囲の外で落とされた値を「鳴っていない」にしない。印を見て言い分ける
        out = {x.get("category") for x in d.get("scope_redacted") or []}
        fg = (d.get("foreground") or {}).get("title")
        media = (d.get("media") or {}).get("title")
        bits = ["前面は範囲の外" if "status" in out else f"前面は「{fg}」" if fg else None,
                "再生は範囲の外" if "media" in out
                else f"再生中は「{media}」" if media else "何も鳴っていません",
                "音量は範囲の外" if "volume" in out
                else f"音量{d['volume']}%" if d.get("volume") is not None else None]
        return "、".join(b for b in bits if b) + "です。"
    if verb == "window.list":
        titles = [w.get("title") for w in d.get("windows") or [] if w.get("title")]
        return ("開いているのは、" + "、".join(titles[:8]) + "です。"
                if titles else "開いている窓はありません。")
    if verb == "window.focus":
        name = meta.get("query")
        if d.get("verified", True) is False or "foreground_denied" in degraded:
            return "前に出せませんでした。"
        return f"{name}を前に出しました。" if name else "前に出しました。"
    if verb == "window.close":
        if d.get("asked_to_save"):
            return "保存の確認が出ているので、そこで止めています。"
        return "閉じました。" if d.get("closed", True) else "閉じませんでした。"
    if verb == "memo.add":
        return "メモしました。"
    if verb == "inventory.collect":
        return "実機を調べました。"
    return "できました。"

def remember(led, steps, results):
    """開けたアプリは台帳へ入れます。2回目から呼び方で済むようにするためです。"""
    changed = False
    for s, r in zip(steps, results):
        if not r.get("ok", True):
            continue
        d, meta = r.get("data") or {}, s["meta"]
        if meta.get("ingest") and d:
            L.ingest(led, d, source="inventory.collect")
            changed = True
        if s["logical"] != "app.open":
            continue
        entry = key = None
        if meta.get("promote") and meta.get("app_key"):
            key, entry = meta["app_key"], dict(meta["app_entry"])
        elif d.get("resolved_entry"):
            entry = dict(d["resolved_entry"])
            key = entry.pop("key", None) or L.norm(entry.get("label")
                                                   or meta.get("query") or "")
        if entry and key:
            alias = meta.get("alias_used")
            if alias and alias not in ([entry.get("label")]
                                       + (entry.get("aliases") or [])):
                entry["aliases"] = sorted(set((entry.get("aliases") or []) + [alias]))
            entry["confirmed"] = True
            led.setdefault("apps", {})[key] = entry
            changed = True
    return changed


def _pc_candidates(led, s, r):
    out = []
    for c in (r.get("data") or {}).get("candidates") or []:
        key = c.get("id") or c.get("key") or L.norm(c.get("label") or "")
        if not key:
            continue
        if c.get("target"):
            led.setdefault("candidates", L.template()["candidates"])["apps"][key] = {
                "label": c.get("label") or key, "aliases": c.get("aliases") or [],
                "target": c["target"], "process": c.get("process"),
                "note": c.get("detail"), "source": "app_search", "confirmed": False}
        out.append({"id": f"cand:{key}", "label": c.get("label") or key,
                    "detail": c.get("detail"),
                    "rerun": call_line("app.open", s["meta"].get("args") or [],
                                       s["meta"].get("opt") or {},
                                       {"id": f"cand:{key}"})})
    return out


def finish(led, verb, steps, got, opt, path):
    results, ms = got["_results"], got["_ms"]
    degraded = [d for s in steps for d in s["degraded"]] + \
        [d for r in results for d in (r.get("degraded") or [])]
    changed = remember(led, steps, results)
    for s, r in zip(steps, results):
        if (r.get("error") or {}).get("code") == "ambiguous" \
                and s["logical"] == "app.open":
            cands = _pc_candidates(led, s, r)
            if cands:
                L.save(led, path)
                return ambiguous(verb, s["meta"].get("query") or verb, cands,
                                 "app_search",
                                 hint="PCで複数に当たります。候補を添えて1回だけ聞いてください")
    failures = [(s, r) for s, r in zip(steps, results) if not r.get("ok", True)]
    data = {"steps": [{"verb": s["logical"], "app_verb": s["call"]["verb"],
                       "ok": r.get("ok", True), "data": r.get("data") or {},
                       "error": r.get("error"),
                       # 読み上げを削っても、選んだものと頼まれた言葉は残す
                       **{k: s["meta"][k] for k in ("picked", "pick", "request", "label", "url")
                          if s["meta"].get(k) is not None}}
                      for s, r in zip(steps, results)]}
    if len(results) == 1:
        data = {**(results[0].get("data") or {}), **data}
    if opt.get("one_off") and not failures:
        grp = next((s["meta"].get("group") for s in steps
                    if s["meta"].get("group")), None)
        fields = ([(f"defaults.{grp}.service", opt["service"])]
                  if grp and opt.get("service") else []) + \
                 ([(f"defaults.{grp}.monitor", opt["monitor"])]
                  if grp and opt.get("monitor") else [])
        for field, raw in fields:
            try:
                note = L.note_correction(led, field, raw)
            except ValueError:
                continue
            changed = True
            if note.get("suggest"):
                sg = note["suggest"]
                data["suggest_default"] = {
                    "field": field, "current": sg["current"],
                    "proposed": sg["value"], "count": sg["count"], "days": sg["days"],
                    "say": (f"{sg['label']}、このところ{sg['value_label']}が多いですね。"
                            f"いつも{sg['value_label']}にしますか。"),
                    "accept": call_line("default.set", [field, str(sg["value"])]),
                    "decline": call_line("correction.decline",
                                         [field, str(sg["value"])])}
    if changed:
        L.save(led, path)
    if failures and len(failures) == len(results):
        err = failures[0][1].get("error") or {"code": "app_error",
                                               "message": "失敗しました"}
        says = {"no_session": "何も鳴っていません。",
                "not_found": err.get("message") or "見つかりませんでした。",
                "unsupported": "そのアプリはこの操作を受け付けませんでした。"}
        return fail(verb, err.get("code", "app_error"), err.get("message", ""),
                    say=says.get(err.get("code"),
                                 "うまくいきませんでした。ログに残しておきます。"),
                    hint=err.get("hint"), data=data, degraded=degraded, ms=ms)
    if failures:
        done = "、".join(say_for(s, r).rstrip("。")
                        for s, r in zip(steps, results) if r.get("ok", True))
        bad = "、".join(s["logical"] for s, _ in failures)
        return envelope(verb, say=f"{done}。ただし{bad}は通りませんでした。",
                        data=data, degraded=degraded, ms=ms)
    # 手順が何手あっても、済んだ回に手ごとの報告は要らない。伝える分が
    # ある手（取り違えの可能性・前に出せなかった等）だけを残す
    says = [say_for(s, r) for s, r in zip(steps, results)]
    telling = [x for s, r, x in zip(steps, results, says)
               if s["meta"].get("report_needed")
               or (r.get("data") or {}).get("verified") is False
               or (r.get("data") or {}).get("asked_to_save")
               or (r.get("data") or {}).get("identification") == "existing_match"]
    say = ("".join(telling) if telling
           else says[-1] if len(steps) <= 2 else "できました。")
    return envelope(verb, say=say, data=data, degraded=degraded, ms=ms)


# ------------------------------------------- 言い終わりの待ちを会話で変える口
# 「もっと待って」「もっと早く送って」は相対の言い方なので default.set では
# 受けられません。台帳の defaults.voice.wait_scale（倍率1つ）を動かし、
# endpointing.py で個々の ms まで展開した config を、アプリ側の動詞
# voice.wait へ送ります。書く場所はアプリが固定していて、こちらはパスを
# 渡しません。生のシェルでファイルを置く形にもしません。この道具が PC へ
# 送るのは kind="verb" だけ、という決まりをここでも守るためです。
#
# アプリは発話のたびに endpointing.json の更新時刻を見て読み直すので、
# 変えた直後の一言から効きます。PC へ置けなかったときも台帳は先に残し、
# voice.wait sync で置き直せます。台帳が正本で、PC 側はその写しです。
#
# 引数なしは sync のままにしてあります。今の値を聞くのは「今は？」か
# --get で、こちらは台帳を答えたうえで、PC で今効いている値も
# config なしの動詞で確かめます。ずれていたら置き直しの1行を添えます。
VOICE_WAIT_EXAMPLES = (("短い命令", 1.5, "音楽 を 止め て"),
                       ("ふつうの依頼", 5.0, "わかる"),
                       ("けどで止まる", 3.3, "字幕 な ん だ けど"),
                       ("長く考え中", 9.0, "重なる から"))
# アプリ側の WaitMsExamples も同じ例です。片方だけ直すと、返事の数字と
# 実際に聞く待ちが食い違います


def _wait_examples(cfg):
    return {k: EP.wait_ms(sec, t, cfg)[0] for k, sec, t in VOICE_WAIT_EXAMPLES}


def _wait_label(scale):
    return "ふつう" if abs(scale - 1.0) < 0.01 else f"既定の{scale:g}倍"


def _wait_say_examples(examples):
    sec = lambda ms: f"{ms / 1000:.2f}".rstrip("0").rstrip(".")
    return (f"短い命令で{sec(examples['短い命令'])}秒、"
            f"「けど」で止まったら{sec(examples['けどで止まる'])}秒待つ形です。")


def _voice_wait_current(led, opt, scale):
    """今の値。台帳が正本で、PC 側は確かめに行くだけです。届かなくても
    台帳の答えは返します。聞かれたことに「分かりません」で返すより、
    確かめられなかった分を添えて答える方が役に立ちます。"""
    cfg = EP.render_config(scale)
    examples = _wait_examples(cfg)
    data = {"scale": scale, "scale_label": _wait_label(scale),
            "wait_ms_examples": examples, "config": cfg,
            "pc": None, "pc_scale": None, "in_sync": None,
            "pc_path": r"%LOCALAPPDATA%\wake-muse\voice\endpointing.json"}
    say = f"言い終わりの待ちは今{_wait_label(scale)}です。" + _wait_say_examples(examples)
    if opt.get("dry_run"):
        return envelope("voice.wait", transport="local", data=data,
                        degraded=["dry-run なのでPCで今効いている値は聞いていません"],
                        say=say)
    got = send("voice.wait", [step("voice.wait", "voice.wait")], opt)
    result = (got.get("_results") or [None])[0] if "_results" in got else None
    if not result or not result.get("ok", True):
        code = (got.get("error") or (result or {}).get("error") or {}).get("code") or "timeout"
        return envelope("voice.wait", transport="verb", data=data,
                        degraded=[f"PCには届きませんでした（{code}）"],
                        say=say + "ただPCには届かなかったので、向こうで今効いている"
                                  "値までは確かめられていません。")
    pc = result.get("data") or {}
    data.update({"pc": pc, "pc_scale": pc.get("scale"),
                 "in_sync": pc.get("scale") is not None
                            and abs(float(pc["scale"]) - scale) < 0.0005})
    if not data["in_sync"]:
        data["sync"] = call_line("voice.wait", ["sync"])
        data["pending"] = "台帳とPCがずれています。sync で置き直すと揃います"
        say += (f"ただPC側は{_wait_label(float(pc['scale']))}のままなので、"
                "置き直すと揃います。")
    return envelope("voice.wait", transport="verb", data=data,
                    degraded=result.get("degraded") or [], ms=got.get("_ms"), say=say)


def voice_wait(led, args, opt, path):
    text = " ".join(args).strip()
    field = "defaults.voice.wait_scale"
    cur = L.dig(led, field)
    cur = 1.0 if cur is None else float(cur)
    cur = max(EP.DEFAULTS["scale_min"], min(EP.DEFAULTS["scale_max"], cur))
    bare = re.sub(r"[\s？?。.!！]", "", text)
    if opt.get("get") or bare in ("今は", "いまは", "今", "現在", "現在値",
                                  "今いくつ", "いくつ", "get", "show", "status") \
            or any(w in text for w in ("今いくつ", "今どう", "今の待ち",
                                       "現在の待ち", "今はどのくらい")):
        return _voice_wait_current(led, opt, cur)

    step_scale = EP.DEFAULTS["scale_step"]
    longer = ("もっと待", "長く待", "待ちすぎない", "ゆっくり", "長め", "longer",
              "待って", "切れすぎ", "途中で切")
    shorter = ("もっと早く", "早く送", "はやく", "短め", "短く", "shorter",
               "遅い", "待たされ")
    syncing = text in ("sync", "同期", "置き直して", "")
    if syncing:
        wanted = cur
    elif any(w in text for w in ("ふつう", "普通", "既定", "戻して", "reset")):
        wanted = 1.0
    elif any(w in text for w in longer) and "早く" not in text:
        wanted = round(cur * step_scale, 3)
    elif any(w in text for w in shorter):
        wanted = round(cur / step_scale, 3)
    else:
        try:
            wanted = float(L.normalize_value(led, field, text))
        except (ValueError, TypeError) as e:
            return fail("voice.wait", "bad_args", str(e), transport="local",
                        say="待ちの言い方が読めませんでした。「もっと待って」か"
                            "「もっと早く送って」でお願いします。")
    new = max(EP.DEFAULTS["scale_min"], min(EP.DEFAULTS["scale_max"], wanted))
    capped = new != wanted
    changed = new != cur
    if changed:
        L.set_default(led, field, str(new), source=opt.get("source") or "user")
        if not opt.get("dry_run"):
            L.save(led, path)   # PC へ送る前に残す。届かなくても台帳は正本のまま
    cfg = EP.render_config(new)
    examples = _wait_examples(cfg)
    data = {"scale_before": cur, "scale": new, "changed": changed,
            "wait_ms_examples": examples, "config": cfg,
            "undo": (f"{call_line('default.undo', ['言い終わりの待ち'])}"
                     f" && {call_line('voice.wait', ['sync'])}"),
            "pc_path": r"%LOCALAPPDATA%\wake-muse\voice\endpointing.json"}
    if capped:
        data["note"] = "倍率の上限か下限に当たっています"
    steps = [step("voice.wait", "voice.wait", {"config": cfg})]
    if opt.get("dry_run"):
        data.update({"kind": "verb", "payload": payload_for(steps, "voice.wait")})
        return envelope("voice.wait", transport="dry-run", data=data,
                        say=f"(dry-run) 言い終わりの待ちは{_wait_label(new)}で、"
                            "PCへは送っていません。")
    got = send("voice.wait", steps, opt)
    if "_results" not in got:
        err = got.get("error") or {}
        data.update({"pending": "PCへ置けていません。台帳には残っているので、"
                                "戻ったら do.py voice.wait sync",
                     "sync": call_line("voice.wait", ["sync"])})
        return envelope("voice.wait", ok=False, transport="verb", data=data,
                        error={"code": err.get("code") or "timeout",
                               "message": err.get("message") or "PCに届きませんでした",
                               "retryable": True},
                        say="待ちの長さは覚えましたが、PCへ置けませんでした。"
                            + ("「触ってよい範囲」の外でした。"
                               if str(err.get("message") or "").lstrip()
                               .startswith("scope_denied")
                               else "PC操作のトグルがオフかもしれません。"
                               if err.get("code") == "blocked" else "")
                            + "アプリが戻ったら置き直します。")
    result = got["_results"][0]
    if not result.get("ok", True):
        err = result.get("error") or {}
        data.update({"pc": result.get("data") or {},
                     "pending": "PCに弾かれました。台帳には残っています",
                     "sync": call_line("voice.wait", ["sync"])})
        return envelope("voice.wait", ok=False, transport="verb", data=data,
                        error={"code": err.get("code") or "app_error",
                               "message": err.get("message") or "PCに弾かれました",
                               "hint": err.get("hint"), "retryable": False},
                        degraded=result.get("degraded") or [], ms=got.get("_ms"),
                        say="待ちの長さは覚えましたが、アプリに弾かれました。"
                            "今の待ちはそのままです。")
    data["pc"] = result.get("data") or {}
    if syncing:
        say = "言い終わりの待ちを置き直しました。"
    elif capped and not changed:
        say = (f"これ以上は{'長く' if wanted > new else '短く'}できません。"
               f"{_wait_label(new)}が{'上限' if wanted > new else '下限'}です。")
    elif not changed:
        say = f"もう{_wait_label(new)}の待ちです。"
    else:
        say = f"{'もう少し長く待つ' if new > cur else 'もう少し早く送る'}設定にしました。"
    return envelope("voice.wait", transport="verb", data=data,
                    degraded=result.get("degraded") or [], ms=got.get("_ms"), say=say)


# ------------------------------------------- 合言葉の感度を会話で変える口
# 部屋とマイクで最適が違うので、感度は段（-2..+2）1つを台帳に持ち、
# 個々の値へ展開した wake-sensitivity.json をアプリへ置きます。既定の0は
# 離れた小声（「ミューズ」が「ズ」しか残らない）に合わせた構成で、
# 常時側の増幅64倍と、拾い損ねた区間の聞き直しが入っています。
# 「拾ってくれない」は段を上げ、「誤爆が多い」は下げます。-2では聞き直し
# 自体を切るので、動画の音で困る環境ではそこが最後の手です。
WAKE_SENSITIVITY_LEVELS = {
    -2: {"schema": 1, "max_gain": 32, "shelf": 1.0, "redecode": False,
         "redecode_confidence": 0.55, "prefer_physical_mic": True},
    -1: {"schema": 1, "max_gain": 48, "shelf": 1.0, "redecode": True,
         "redecode_confidence": 0.50, "prefer_physical_mic": True},
    0: {"schema": 1, "max_gain": 64, "shelf": 1.5, "redecode": True,
        "redecode_confidence": 0.42, "prefer_physical_mic": True},
    1: {"schema": 1, "max_gain": 128, "shelf": 2.0, "redecode": True,
        "redecode_confidence": 0.36, "prefer_physical_mic": True},
    2: {"schema": 1, "max_gain": 192, "shelf": 2.5, "redecode": True,
        "redecode_confidence": 0.30, "prefer_physical_mic": True},
}
WAKE_SENSITIVITY_LABELS = {-2: "聞き直しなしで一番慎重", -1: "慎重め", 0: "ふつう",
                           1: "敏感め", 2: "一番敏感"}


def _wake_sensitivity_level(led, text):
    """言い方から段を決める。(今の段, 新しい段, syncだけか) か、読めなければ None。"""
    cur = L.dig(led, "defaults.voice.wake_sensitivity")
    cur = 0 if cur is None else max(-2, min(2, int(cur)))
    if text in ("sync", "同期", "置き直して", ""):
        return cur, cur, True
    if any(w in text for w in ("ふつう", "普通", "既定", "戻して", "reset")):
        return cur, 0, False
    if any(w in text for w in ("敏感", "拾って", "拾わ", "聞き取", "反応しな", "遠く", "小さく", "sensitive")):
        return cur, min(2, cur + 1), False
    if any(w in text for w in ("誤爆", "慎重", "勝手に", "うるさい", "鈍く", "strict")):
        return cur, max(-2, cur - 1), False
    try:
        return cur, max(-2, min(2, int(text))), False
    except ValueError:
        return None


def voice_sensitivity(led, args, opt, path):
    text = " ".join(args).strip()
    got = _wake_sensitivity_level(led, text)
    if got is None:
        return fail("voice.sensitivity", "bad_args", text, transport="local",
                    say="感度の言い方が読めませんでした。「もっと敏感に」か「誤爆が多い」でお願いします。")
    cur, new, syncing = got
    changed = new != cur
    if changed:
        L.set_default(led, "defaults.voice.wake_sensitivity", str(new),
                      source=opt.get("source") or "user")
        if not opt.get("dry_run"):
            L.save(led, path)
    cfg = WAKE_SENSITIVITY_LEVELS[new]
    data = {"level_before": cur, "level": new, "label": WAKE_SENSITIVITY_LABELS[new],
            "changed": changed, "config": cfg, "applies_from": "next_utterance",
            "pc_path": r"%LOCALAPPDATA%\wake-muse\voice\wake-sensitivity.json"}
    steps = [step("voice.sensitivity", "voice.sensitivity", {"config": cfg})]
    if opt.get("dry_run"):
        data.update({"kind": "verb", "payload": payload_for(steps, "voice.sensitivity")})
        return envelope("voice.sensitivity", transport="dry-run", data=data,
                        say=f"(dry-run) 合言葉の感度は{WAKE_SENSITIVITY_LABELS[new]}で、PCへは送っていません。")
    sent = send("voice.sensitivity", steps, opt)
    if "_results" not in sent:
        err = sent.get("error") or {}
        data.update({"pending": "PCへ置けていません。台帳には残っているので、戻ったら do.py voice.sensitivity sync",
                     "sync": call_line("voice.sensitivity", ["sync"])})
        return envelope("voice.sensitivity", ok=False, transport="verb", data=data,
                        error={"code": err.get("code") or "timeout",
                               "message": err.get("message") or "PCに届きませんでした",
                               "retryable": True},
                        say="感度は覚えましたが、PCへ置けませんでした。アプリが戻ったら置き直します。")
    result = sent["_results"][0]
    data["pc"] = result.get("data") or {}
    if not result.get("ok", True):
        err = result.get("error") or {}
        return envelope("voice.sensitivity", ok=False, transport="verb", data=data,
                        error={"code": err.get("code") or "app_error",
                               "message": err.get("message") or "PCに弾かれました",
                               "hint": err.get("hint"), "retryable": False},
                        ms=sent.get("_ms"),
                        say="感度は覚えましたが、アプリに弾かれました。今の感度はそのままです。")
    say = (f"合言葉の感度は{WAKE_SENSITIVITY_LABELS[new]}のままです。"
           if not changed else
           f"合言葉の感度を{WAKE_SENSITIVITY_LABELS[new]}にしました。")
    return envelope("voice.sensitivity", transport="verb", data=data,
                    degraded=result.get("degraded") or [], ms=sent.get("_ms"), say=say)


def run(verb, args, opt):
    path = opt.get("ledger") or os.environ.get("WAKE_MUSE_LEDGER", L.LEDGER)
    led = L.load_or_template(path)
    if verb == "voice.wait":
        # 台帳を先に残してから PC へ置く分。plan の「何も送らない」形に
        # 収まらないので、ここでだけ直接受けます
        return voice_wait(led, args, opt, path)
    if verb == "voice.sensitivity":
        return voice_sensitivity(led, args, opt, path)
    kind, body = plan(led, verb, args, opt)
    return _execute(led, verb, kind, body, opt, path)


def _execute(led, verb, kind, body, opt, path):
    """plan が決めた分を実行します。"""
    if kind == "error":
        return body
    if kind == "local":
        name, payload = body
        result, changed = do_local(led, name, payload, path)
        if changed:
            L.save(led, path)
        return result
    steps, locals_ = body if kind == "mixed" else (body, [])
    if not steps:
        results = []
        for name, payload in locals_:
            r, changed = do_local(led, name, payload, path)
            if changed:
                L.save(led, path)
            results.append(r)
        bad = next((r for r in results if not r.get("ok")), None)
        return bad or (results[-1] if results else fail(verb, "bad_args", "手順が空です"))
    got = send(verb, steps, opt)
    if "_results" not in got:
        return got
    result = finish(led, verb, steps, got, opt, path)
    for name, payload in locals_:
        local, changed = do_local(led, name, payload, path)
        if changed:
            L.save(led, path)
        result["data"].setdefault("local", []).append(local)
        if not local.get("ok"):
            result["degraded"].append(f"{local['verb']}: 手元の分が通りませんでした")
        result["say"] = result["say"].rstrip("。") + "。" + local["say"]
    return result


def main(argv):
    if not argv or argv[0] in ("-h", "--help"):
        print(__doc__)
        return 0
    verb = argv[0]
    args, opt = parse_for(verb, argv[1:])
    try:
        result = run(verb, args, opt)
    except Exception as e:      # 声の命令でスタックトレースを読み上げさせません
        result = fail(verb, "app_error", f"{type(e).__name__}: {e}",
                      say="うまくいきませんでした。ログに残しておきます。",
                      transport="local")
    print(result["say"] if opt.get("say_only")
          else json.dumps(result, ensure_ascii=False, indent=2))
    return 0 if result.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
