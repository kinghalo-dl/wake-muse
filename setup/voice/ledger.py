#!/usr/bin/env python3
"""wake-muse の音声命令が使う台帳 (ledger.json) の読み書き。

台帳は、利用者ごとに違うものを置く場所です。いつものサービス、音量、
モニター、よく使うアプリの呼び方、覚えたやり方。アプリ本体はプレーンで、
何をどこまでやってよいかという制限はプロンプト側にあります。この台帳は
その制限と既定値の実体で、`do.py` が解決します。Muse が命令のたびに
読むものではありません。

未決定は null のまま残します。棚卸しで見つかったものは候補 (candidates)
であって既定値ではありません。入っていることと、いつも使うことは別です。

  ledger.py init                  空の器を作る (既存があれば触らない)
  ledger.py ingest inventory.json 実機の棚卸しを候補として入れる
  ledger.py setup                 最初の会話の計画 (質問は最大5つ) を JSON で出す
  ledger.py check                 書式の検査。問題があれば列挙して exit 1
  ledger.py get defaults.music    一部を見る

資格情報は入れません。サービス名、URL、パス、名前だけを持ちます。
"""
import copy, json, os, re, sys, unicodedata
from datetime import datetime, timedelta, timezone

HERE = os.path.dirname(os.path.abspath(__file__))
LEDGER = os.path.join(HERE, "ledger.json")
SCHEMA = 1


def now():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def template():
    """空の器。利用者固有の値は1つも入っていません。"""
    return {
        "schema": SCHEMA,
        "updated_at": now(),
        # アプリ側で選んだ権限レベルの控え (2 か 3)。正本はアプリの設定で、
        # ここを書き換えても権限は上がりません。Muse が「管理者モードを
        # 頼んでよい環境か」を知るための記録です。
        "permission_level": None,
        # 作業場所。アプリは範囲を強制しないので、これはプロンプト側の約束の
        # 実体です。利用者が明示したものだけを入れます。
        "work_scope": {
            "monitor": None,          # monitors のキー
            "folder": None,           # 作業フォルダ (Windows のパス)
            "allowed_windows": [],    # [{label, process, title_contains, note}]
            "new_window": True,       # 作業はいつも新しいウィンドウで
            "close_when_done": True,  # 終わったら作業ウィンドウを閉じて戻す
            "note": None,
        },
        "defaults": {
            "music": {"service": None, "usual": None, "volume": None,
                      "monitor": None, "enabled": True},
            "video": {"service": None, "usual": None, "monitor": None,
                      "enabled": True},
            "browser": {"app": None, "monitor": None, "new_window": True},
            "volume": {"normal": None, "quiet": None, "step": 10},
            "memo": {"where": "muse", "pc_path": None},
            "weather": {"place": None, "latitude": None, "longitude": None,
                        "timezone": None},
            "calendar": {"service": None, "duration_min": None},
            # 言い終わりの判定で無音を待つ長さの倍率。1.0 が既定で、大きいほど
            # 長く待つ。個々の ms は endpointing.py が持ち、利用者が触るのはこれ1つ
            "voice": {"wait_scale": 1.0},
        },
        "services": {},    # 選ばれたサービスの URL の組み立て方
        "monitors": {},    # 実測したモニター。事実なので棚卸しから直接入ります
        "apps": {},        # よく使うアプリ。キーは短い名前、aliases が呼び方
        "links": {},       # 名前 -> {url, aliases, monitor}
        "routines": {},    # 名前 -> {aliases, steps, defaults, note}
        "scenes": {},      # 場面 -> {aliases, defaults, note}。既定値の上書きだけ
        "shortcuts": [],   # 覚えたやり方。探索して成功したらここへ
        "candidates": {"apps": {}, "services": {}, "browsers": [],
                       "audio_devices": [], "microphones": [],
                       "current_volume": None, "ingested_at": None,
                       "source": None},
        "preference_state": {"history": [], "corrections": [],
                             "trial_failures": [], "meta": {}},
        "notes": [],
    }


# URL の組み立て方だけを知っているサービス。既定に選ぶのは利用者です。
# search_url の {q} は URL エンコード済みの検索語です。
KNOWN_SERVICES = {
    "youtube": {"label": "YouTube", "kind": "video", "also": ["music"],
                "search_url": "https://www.youtube.com/results?search_query={q}"},
    "youtube_music": {"label": "YouTube Music", "kind": "music",
                      "search_url": "https://music.youtube.com/search?q={q}"},
    "spotify": {"label": "Spotify", "kind": "music",
                "search_url": "https://open.spotify.com/search/{q}"},
    "amazon_music": {"label": "Amazon Music", "kind": "music",
                     "search_url": "https://music.amazon.co.jp/search/{q}"},
    "apple_music": {"label": "Apple Music", "kind": "music",
                    "search_url": "https://music.apple.com/jp/search?term={q}"},
    "prime_video": {"label": "Prime Video", "kind": "video",
                    "search_url": "https://www.amazon.co.jp/s?k={q}&i=instant-video"},
    "netflix": {"label": "Netflix", "kind": "video",
                "search_url": "https://www.netflix.com/search?q={q}"},
    "twitch": {"label": "Twitch", "kind": "video",
               "search_url": "https://www.twitch.tv/search?term={q}"},
    "niconico": {"label": "ニコニコ動画", "kind": "video",
                 "search_url": "https://www.nicovideo.jp/search/{q}"},
}


def load(path=LEDGER):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def save(led, path=LEDGER):
    led["updated_at"] = now()
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(led, f, ensure_ascii=False, indent=2)
        f.write("\n")
    os.replace(tmp, path)


def load_or_template(path=LEDGER):
    return load(path) if os.path.exists(path) else template()


def norm(s):
    """呼び方の照合用。全半角、大小、空白の揺れだけを吸収します。"""
    return unicodedata.normalize("NFKC", str(s)).lower().replace(" ", "").replace("　", "")


def find(entries, name):
    """キー、label、aliases のどれかで引きます。

    完全一致を優先し、次に部分一致が1件だけのとき。2件以上当たったら
    (None, [候補キー]) を返して、呼び側に聞き返させます。
    """
    if not name:
        return None, []
    n = norm(name)
    exact, partial = [], []
    for key, e in (entries or {}).items():
        e = e or {}
        names = [key, e.get("label", ""), e.get("title", "")] + list(e.get("aliases") or [])
        norms = [norm(x) for x in names if x]
        if n in norms:
            exact.append(key)
        elif any(n in x or x in n for x in norms if x):
            partial.append(key)
    for hits in (exact, partial):
        if len(hits) == 1:
            return hits[0], hits
        if len(hits) > 1:
            return None, hits
    return None, []


def dig(led, dotted):
    cur = led
    for p in dotted.split("."):
        if not isinstance(cur, dict) or p not in cur:
            return None
        cur = cur[p]
    return cur


def put(led, dotted, value):
    cur, parts = led, dotted.split(".")
    for part in parts[:-1]:
        cur = cur.setdefault(part, {})
    cur[parts[-1]] = value


# ------------------------------------------------------------------ 棚卸し
def ingest(led, inv, source="inventory.json"):
    """実機の棚卸しを取り込みます。

    モニターは実測した事実なので本表へ入れます。アプリとサービスは候補の
    ままです。既定値を1つも決めません。
    """
    c = led.setdefault("candidates", template()["candidates"])
    added = {"apps": 0, "services": 0, "monitors": 0}
    for a in inv.get("apps") or []:
        if not isinstance(a, dict):
            continue
        key = a.get("key") or norm(a.get("name") or a.get("label") or "")
        if not key:
            continue
        c["apps"][key] = {
            "label": a.get("name") or a.get("label") or key,
            "aliases": a.get("aliases") or [],
            "target": a.get("target") or _target_from(a),
            "process": a.get("process"),
            "note": a.get("note"),
            "source": "inventory", "confirmed": False,
        }
        added["apps"] += 1
    for s in inv.get("services") or []:
        key = s.get("key") if isinstance(s, dict) else s
        if not key:
            continue
        base = dict(KNOWN_SERVICES.get(key, {"label": key, "kind": None,
                                             "search_url": None}))
        if isinstance(s, dict):
            base.update({k: v for k, v in s.items()
                         if k != "key" and v is not None})
        c["services"][key] = base
        added["services"] += 1
    for i, m in enumerate(inv.get("monitors") or []):
        if not isinstance(m, dict):
            continue
        key = m.get("key") or ("main" if m.get("primary") else f"monitor{i + 1}")
        old = (led.get("monitors") or {}).get(key) or {}
        led.setdefault("monitors", {})[key] = {
            # 利用者が付けた呼び方は、棚卸しのやり直しで消しません
            "label": old.get("label") or m.get("label") or key,
            "aliases": old.get("aliases") or m.get("aliases") or [],
            "rect": m.get("rect"), "work_area": m.get("work_area"),
            "device": m.get("device"), "primary": bool(m.get("primary")),
            "dpi_scale": m.get("dpi_scale"),
        }
        added["monitors"] += 1
    for k in ("browsers", "audio_devices", "microphones"):
        if inv.get(k) is not None:
            c[k] = inv[k]
    if inv.get("current_volume") is not None:
        c["current_volume"] = inv["current_volume"]
    c["ingested_at"], c["source"] = now(), source
    return added


def _target_from(a):
    """棚卸しの平たい書式を、アプリの起動先の形へ揃えます。"""
    if a.get("uri"):
        return {"type": "uri", "uri": a["uri"]}
    if a.get("app_id"):
        return {"type": "aumid", "app_id": a["app_id"]}
    if a.get("path"):
        t = {"type": "shortcut" if str(a["path"]).lower().endswith((".lnk", ".url"))
             else "exe",
             "path": a["path"]}
        if a.get("args"):
            t["arguments"] = a["args"]
        if a.get("working_dir"):
            t["working_dir"] = a["working_dir"]
        return t
    return None


# ------------------------------------------------------------------ 既定値
FIELDS = {
    "permission_level": ("権限レベル", ["権限", "権限レベル", "レベル"], "permission"),
    "work_scope.monitor": ("作業画面", ["作業画面", "作業モニター", "作業場所のモニター"], "monitor"),
    "work_scope.folder": ("作業フォルダ", ["作業フォルダ"], "text"),
    "defaults.music.service": ("音楽の再生", ["音楽", "音楽のサービス", "音楽サービス"], "service:music"),
    "defaults.music.usual": ("いつものプレイリスト", ["いつものプレイリスト", "プレイリスト", "いつもの曲"], "text"),
    "defaults.music.volume": ("音楽の開始音量", ["音楽の音量", "音楽の開始音量"], "volume"),
    "defaults.music.monitor": ("音楽の出し先", ["音楽の出し先", "音楽のモニター"], "monitor"),
    "defaults.music.enabled": ("音楽を出すか", ["音楽を出すか"], "bool"),
    "defaults.video.service": ("動画の再生", ["動画", "動画のサービス", "動画サービス"], "service:video"),
    "defaults.video.usual": ("いつものチャンネル", ["いつものチャンネル", "動画のいつもの"], "text"),
    "defaults.video.monitor": ("動画の出し先", ["動画の出し先", "動画のモニター", "動画を出す場所"], "monitor"),
    "defaults.video.enabled": ("動画を出すか", ["動画を出すか"], "bool"),
    "defaults.browser.app": ("ブラウザ", ["ブラウザ"], "app"),
    "defaults.browser.monitor": ("リンクの出し先", ["リンクの出し先", "リンクのモニター"], "monitor"),
    "defaults.browser.new_window": ("新しいウィンドウで開くか", ["新しいウィンドウ"], "bool"),
    "defaults.volume.normal": ("いつもの音量", ["いつもの音量", "普通の音量", "ふつうの音量"], "volume"),
    "defaults.volume.quiet": ("小さめの音量", ["小さめ", "ちいさめ", "小さめの音量", "静かな音量"], "volume"),
    "defaults.volume.step": ("音量の刻み", ["音量の刻み", "刻み"], "int"),
    "defaults.memo.where": ("メモの置き場", ["メモの置き場"], "memo_where"),
    "defaults.memo.pc_path": ("PC側のメモのファイル", ["メモのパス"], "text"),
    "defaults.weather.place": ("天気の地点", ["天気の地点", "天気"], "text"),
    "defaults.weather.latitude": ("天気の緯度", ["緯度"], "float"),
    "defaults.weather.longitude": ("天気の経度", ["経度"], "float"),
    "defaults.weather.timezone": ("天気のタイムゾーン", ["タイムゾーン"], "text"),
    "defaults.calendar.service": ("予定の行き先", ["予定の行き先", "カレンダー"], "text"),
    "defaults.calendar.duration_min": ("予定の既定の長さ", ["予定の長さ"], "int"),
    "defaults.voice.wait_scale": ("言い終わりの待ち", ["言い終わりの待ち", "無音の待ち", "待ち時間", "聞き取りの待ち", "voice.wait_scale", "voice.wait"], "wait_scale"),
}
_FIELD_ALIASES = {norm(a): f for f, (_, aliases, _) in FIELDS.items()
                  for a in aliases + [f]}

# サービス名は音声の文字化で一番崩れるので、崩れた形も入れてあります
SERVICE_ALIASES = {
    "spotify": ["spotify", "スポティファイ", "スポティフィ", "すぽてぃふぁい"],
    "youtube": ["youtube", "yt", "ユーチューブ", "ゆーちゅーぶ", "ようつべ"],
    "youtube_music": ["youtube music", "ユーチューブミュージック", "ようつべミュージック"],
    "amazon_music": ["amazon music", "アマゾンミュージック", "アマミュ"],
    "apple_music": ["apple music", "アップルミュージック"],
    "prime_video": ["prime video", "プライムビデオ", "アマプラ", "アマゾンプライム"],
    "netflix": ["netflix", "ネットフリックス", "ネトフリ"],
    "twitch": ["twitch", "ツイッチ"],
    "niconico": ["niconico", "ニコニコ", "ニコ動", "ニコニコ動画"],
}
_SERVICE_ALIASES = {norm(a): k for k, aliases in SERVICE_ALIASES.items()
                    for a in aliases + [k]}


def resolve_field(name):
    return _FIELD_ALIASES.get(norm(str(name).strip()))


def field_label(field):
    return FIELDS.get(field, (field, [], "text"))[0]


def service_groups(entry):
    e = entry or {}
    return [e["kind"]] + list(e.get("also") or []) if e.get("kind") else []


def _number(raw):
    m = re.search(r"-?\d+(?:\.\d+)?", unicodedata.normalize("NFKC", str(raw)))
    return float(m.group()) if m else None


def normalize_value(led, field, raw):
    """値の揺れを吸収します。決められない値は ValueError で、推測では入れません。"""
    if raw is None or str(raw).strip() in ("なし", "無し", "消して", "未決定", "null", ""):
        return None
    kind = FIELDS.get(field, ("", [], "text"))[2]
    raw = str(raw).strip()
    if kind == "permission":
        n = _number(raw)
        if n not in (2, 3):
            raise ValueError("権限レベルは2か3だけです。PC操作そのもののオンオフは"
                             "アプリのトグルで、台帳には持ちません")
        return int(n)
    if kind.startswith("service"):
        key = _SERVICE_ALIASES.get(norm(raw))
        if not key:
            for pool in (led.get("services"), (led.get("candidates") or {}).get("services")):
                key, hits = find(pool, raw)
                if key:
                    break
                if len(hits) > 1:
                    raise ValueError(f"{raw} は {hits} のどちらとも読めます")
        if not key:
            raise ValueError(f"サービス {raw} を知りません。URLの組み立て方が分からない"
                             "ままでは再生できないので、推測では入れません")
        return key
    if kind == "monitor":
        key, hits = find(led.get("monitors"), raw)
        if not key:
            known = [f"{k}({(v or {}).get('label')})"
                     for k, v in (led.get("monitors") or {}).items()]
            raise ValueError(f"モニター {raw} が台帳にありません"
                             f"（あるのは {known or '未棚卸し'}）")
        return key
    if kind == "app":
        key, _ = find(led.get("apps"), raw)
        if not key:
            key, _ = find((led.get("candidates") or {}).get("apps"), raw)
        if not key:
            raise ValueError(f"アプリ {raw} が台帳にも棚卸しにもありません")
        return key
    if kind in ("volume", "int", "float"):
        n = _number(raw)
        if n is None:
            raise ValueError(f"{field_label(field)} の値 {raw} から数値が取れません")
        return (max(0, min(100, int(round(n)))) if kind == "volume"
                else int(n) if kind == "int" else n)
    if kind == "bool":
        if norm(raw) in ("true", "はい", "出す", "オン", "on", "1", "yes"):
            return True
        if norm(raw) in ("false", "いいえ", "出さない", "オフ", "off", "0", "no"):
            return False
        raise ValueError(f"{raw} をはい/いいえに読めません")
    if kind == "wait_scale":
        # 「もっと待って」は相対の言い方なので do.py voice.wait が受けます。
        # ここは絶対値だけ（倍率か、はやい/ふつう/ゆっくり）。上限と下限は
        # endpointing.py の scale_min / scale_max と同じ値です
        presets = {"はやい": 0.75, "早い": 0.75, "速い": 0.75, "ふつう": 1.0, "普通": 1.0,
                   "既定": 1.0, "ゆっくり": 1.35, "長め": 1.35, "短め": 0.75}
        if raw in presets:
            return presets[raw]
        n = _number(raw)
        if n is None:
            raise ValueError(f"{raw} を待ちの倍率に読めません（はやい / ふつう / ゆっくり か倍率）")
        return max(0.6, min(1.8, round(n, 3)))
    if kind == "memo_where":
        if norm(raw) in ("muse", "こっち", "手元"):
            return "muse"
        if norm(raw) in ("pc", "パソコン", "向こう"):
            return "pc"
        raise ValueError("メモの置き場は muse か pc です")
    return raw


def value_label(led, field, value):
    if value is None:
        return "未決定"
    kind = FIELDS.get(field, ("", [], "text"))[2]
    if kind == "permission":
        return f"レベル{value}"
    if kind.startswith("service"):
        e = ((led.get("services") or {}).get(value)
             or ((led.get("candidates") or {}).get("services") or {}).get(value)
             or KNOWN_SERVICES.get(value) or {})
        return e.get("label") or str(value)
    if kind == "monitor":
        return ((led.get("monitors") or {}).get(value) or {}).get("label") or str(value)
    if kind == "volume":
        return f"{value}%"
    if kind == "bool":
        return "はい" if value else "いいえ"
    if kind == "wait_scale":
        return "ふつう" if abs(float(value) - 1.0) < 0.01 else f"既定の{float(value):g}倍"
    return str(value)


def pref(led):
    p = led.setdefault("preference_state",
                       {"history": [], "corrections": [],
                        "trial_failures": [], "meta": {}})
    for k, v in (("history", []), ("corrections", []),
                 ("trial_failures", []), ("meta", {})):
        p.setdefault(k, v)
    return p


def _adopt(led, field, value):
    """選ばれた候補を本表へ写します。棚卸しの実測を落とさないためです。"""
    if value is None:
        return
    kind = FIELDS.get(field, ("", [], ""))[2]
    table = ("services" if kind.startswith("service")
             else "apps" if kind == "app" else None)
    if table and value not in (led.get(table) or {}):
        src = ((led.get("candidates") or {}).get(table) or {}).get(value)
        if src is not None:
            led.setdefault(table, {})[value] = {**copy.deepcopy(src),
                                                "confirmed": True}
        elif table == "services" and value in KNOWN_SERVICES:
            led.setdefault(table, {})[value] = dict(KNOWN_SERVICES[value])


def set_default(led, field, raw, source="user", verified=False, at=None):
    value = normalize_value(led, field, raw)
    before = dig(led, field)
    p, at = pref(led), at or now()
    out = {"field": field, "label": field_label(field), "before": before,
           "after": value, "before_label": value_label(led, field, before),
           "after_label": value_label(led, field, value),
           "changed": before != value, "source": source,
           "verified": bool(verified), "at": at}
    if not out["changed"]:
        return out
    p["history"].append({"field": field, "before": before, "after": value,
                         "at": at, "source": source,
                         "meta_before": p["meta"].get(field)})
    p["history"] = p["history"][-30:]
    _adopt(led, field, value)
    put(led, field, value)
    p["meta"][field] = {"source": source, "verified": bool(verified), "at": at}
    p["corrections"] = [c for c in p["corrections"] if c["field"] != field]
    if verified:
        p["trial_failures"] = [t for t in p["trial_failures"]
                               if not (t["field"] == field and t["value"] == value)]
    out["after_label"] = value_label(led, field, value)
    return out


def undo_default(led, field=None):
    """直前の変更を1つ戻します。戻す操作自体は履歴に積みません。"""
    p = pref(led)
    idx = next((i for i in range(len(p["history"]) - 1, -1, -1)
                if field is None or p["history"][i]["field"] == field), None)
    if idx is None:
        return None
    h = p["history"].pop(idx)
    put(led, h["field"], h["before"])
    if h.get("meta_before"):
        p["meta"][h["field"]] = h["meta_before"]
    else:
        p["meta"].pop(h["field"], None)
    p["corrections"] = [c for c in p["corrections"] if c["field"] != h["field"]]
    return {"field": h["field"], "label": field_label(h["field"]),
            "before": h["after"], "after": h["before"],
            "before_label": value_label(led, h["field"], h["after"]),
            "after_label": value_label(led, h["field"], h["before"]),
            "changed": True}


# その場だけの訂正は、直近30日で3回、しかも2日以上にまたがったら1回だけ
# 聞きます。同じ日の3回はその日の都合でしかありません。
CORRECTION = {"count": 3, "days": 2, "window_days": 30,
              "suggested_cooldown_days": 7, "declined_cooldown_days": 60}


def _when(at=None):
    if isinstance(at, datetime):
        return at if at.tzinfo else at.replace(tzinfo=timezone.utc)
    if isinstance(at, str):
        return datetime.fromisoformat(at.replace("Z", "+00:00"))
    return datetime.now(timezone.utc)


def note_correction(led, field, raw, at=None):
    value, current = normalize_value(led, field, raw), dig(led, field)
    base = {"field": field, "label": field_label(field), "current": current,
            "value": value, "current_label": value_label(led, field, current),
            "value_label": value_label(led, field, value)}
    if current is None:
        return {**base, "recorded": False, "reason": "no_default"}
    if value == current:
        return {**base, "recorded": False, "reason": "same_as_default"}
    when, p = _when(at), pref(led)
    entry = next((c for c in p["corrections"]
                  if c["field"] == field and c["value"] == value), None)
    if entry is None:
        entry = {"field": field, "value": value, "ats": [],
                 "suggested_at": None, "declined_at": None}
        p["corrections"].append(entry)
    declined = _when(entry["declined_at"]) if entry.get("declined_at") else None
    if declined and when - declined >= timedelta(days=CORRECTION["declined_cooldown_days"]):
        entry["declined_at"] = declined = None
    entry["ats"] = [a for a in entry["ats"]
                    if when - _when(a) <= timedelta(days=CORRECTION["window_days"])]
    entry["ats"].append(when.isoformat())
    days = len({_when(a).date() for a in entry["ats"]})
    suggested = _when(entry["suggested_at"]) if entry.get("suggested_at") else None
    due = (len(entry["ats"]) >= CORRECTION["count"] and days >= CORRECTION["days"]
           and not declined
           and not (suggested and when - suggested
                    < timedelta(days=CORRECTION["suggested_cooldown_days"])))
    out = {**base, "recorded": True, "count": len(entry["ats"]), "days": days}
    if due:
        entry["suggested_at"] = when.isoformat()
        out["suggest"] = {**base, "count": len(entry["ats"]), "days": days}
    return out


def decline_correction(led, field, raw, at=None):
    value, when, p = normalize_value(led, field, raw), _when(at), pref(led)
    entry = next((c for c in p["corrections"]
                  if c["field"] == field and c["value"] == value), None)
    if entry is None:
        entry = {"field": field, "value": value, "ats": [], "suggested_at": None}
        p["corrections"].append(entry)
    entry.update(ats=[], declined_at=when.isoformat())
    return {"field": field, "label": field_label(field), "value": value,
            "value_label": value_label(led, field, value),
            "quiet_for_days": CORRECTION["declined_cooldown_days"]}


def record_trial_failure(led, field, raw, note=None, at=None):
    """試して動かなかったもの。確定せず、次の計画で提案し直しません。"""
    value, p = normalize_value(led, field, raw), pref(led)
    p["trial_failures"] = [t for t in p["trial_failures"]
                           if not (t["field"] == field and t["value"] == value)]
    p["trial_failures"].append({"field": field, "value": value, "note": note,
                                "at": at or now()})
    return {"field": field, "label": field_label(field), "value": value,
            "value_label": value_label(led, field, value), "note": note,
            "current": dig(led, field)}


def _merge(dst, src):
    for k, v in (src or {}).items():
        if isinstance(v, dict) and isinstance(dst.get(k), dict):
            _merge(dst[k], v)
        else:
            dst[k] = copy.deepcopy(v)
    return dst


def effective_defaults(led, overrides=()):
    """優先順位は 明示指定 > ルーチンや場面 > 既定値。明示指定は呼び側が後で当てます。"""
    d = _merge(template()["defaults"], led.get("defaults") or {})
    for o in overrides or ():
        if o:
            _merge(d, o)
    return d


def check_overrides(o):
    if o is None:
        return []
    if not isinstance(o, dict):
        return ["defaults は {\"music\": {\"service\": ...}} の形です"]
    known, out = template()["defaults"], []
    for grp, vals in o.items():
        if grp not in known or not isinstance(vals, dict):
            out.append(f"知らない既定値のグループです: {grp}")
            continue
        out += [f"知らない既定値です: {grp}.{k}" for k in vals
                if k not in known[grp]]
    return out


# ------------------------------------------------------------ 最初の会話
DO = os.path.join(HERE, "do.py")


def _service_candidates(led, grp):
    inv = {k: v for k, v in ((led.get("candidates") or {}).get("services") or {}).items()
           if grp in service_groups(v)}
    src, source = ((inv, "inventory") if inv else
                   ({k: v for k, v in KNOWN_SERVICES.items()
                     if grp in service_groups(v)}, "known"))
    failed = {(t["field"], t["value"]): t.get("note")
              for t in pref(led)["trial_failures"]}
    field, out = f"defaults.{grp}.service", []
    for k, v in src.items():
        c = {"id": k, "label": (v or {}).get("label") or k, "source": source,
             "logged_in": (v or {}).get("logged_in"),
             "evidence": (v or {}).get("evidence")}
        if (field, k) in failed:
            c["trial_failed"] = failed[(field, k)] or "試して動きませんでした"
        out.append(c)
    return out


def _proposal(candidates):
    """証拠が1つに絞れるときだけ提案にします。黙って既定にはしません。"""
    live = [c for c in candidates if not c.get("trial_failed")]
    logged = [c for c in live if c.get("logged_in")]
    if len(logged) == 1:
        return {**logged[0], "because": "ログイン済みなのがこれだけでした"}
    if len(live) == 1 and live[0]["source"] == "inventory":
        return {**live[0], "because": "実機で見つかったのがこれだけでした"}
    return None


def setup_plan(led):
    """最初の会話の計画。質問は権限レベルを含めて最大5つです。

    Muse が先に実機を調べ、証拠から決められるものは提案にし、本人にしか
    分からないものだけ聞きます。どれも飛ばして進めます。飛ばした分は、
    その機能を最初に使うときに `no_default` として1つ聞きます。
    """
    d = effective_defaults(led)
    scope = led.get("work_scope") or {}
    monitors = [{"id": k, "label": (v or {}).get("label") or k,
                 "rect": (v or {}).get("rect"),
                 "primary": bool((v or {}).get("primary"))}
                for k, v in (led.get("monitors") or {}).items()]
    qs = []

    if led.get("permission_level") not in (2, 3):
        qs.append({
            "id": "permission",
            "ask": "PC操作の権限はレベル2とレベル3のどちらにしますか",
            "explain": ("レベル2は読み書き、シェル、入力、撮影、動詞の全部です。"
                        "レベル3はそれに加えて管理者モードを使えます。管理者モードは"
                        "必要なときにそのつど始めるもので、アプリを再起動すると"
                        "通常権限に戻ります。弱い権限はありません。PC操作そのものの"
                        "オンオフとマイクのミュートは、アプリの表のトグルでいつでも"
                        "切り替えられます。"),
            "candidates": [{"id": 2, "label": "レベル2（ふだんの作業は全部）"},
                           {"id": 3, "label": "レベル3（+管理者モード）"}],
            "proposal": {"id": 2, "because": "管理者権限が要る作業が出てから上げられます"},
            "trial": ("利用者がアプリの設定でレベルを選び、PC操作のトグルをオンにしてから、"
                      f"python3 {DO} status で muse_session の permission_level が"
                      "選んだ値になっていることを確かめます。設定ファイルを Muse が"
                      "書き換えてレベルを上げてはいけません。"),
            "confirm": f"python3 {DO} default.set 権限 <2か3> --verified --source setup",
            "on_failure": "アプリが起動しているか、トグルがオンか、中継に届いているかを見ます",
            "if_skipped": "PC操作は使えません。合言葉と通話だけが動きます",
        })

    if not scope.get("monitor"):
        only = monitors[0] if len(monitors) == 1 else None
        qs.append({
            "id": "work_scope",
            "ask": ("私が作業に使っていいモニターとフォルダを教えてください。"
                    "触っていいウィンドウも、決まっているものがあれば一緒に"),
            "explain": ("アプリは範囲を強制しません。だからここで決めたものが約束そのもの"
                        "になります。作業はいつも新しいウィンドウで開き、終わったら"
                        "閉じて元に戻す、を既定にしています。"),
            "candidates": monitors,
            "proposal": ({**only, "because": "モニターが1枚だけでした"} if only else None),
            "trial": (f"python3 {DO} status でモニター構成の実測が返ることを見ます。"
                      "画面は動かしません。フォルダは存在だけを確かめ、無ければ"
                      "作ってよいか聞きます。"),
            "confirm": (f"python3 {DO} scope.save --monitor <id> --folder '<パス>'"
                        " --allow '<プロセス名>' --verified"),
            "on_failure": "棚卸しをやり直します。モニターが取れていないと配置は推測しません",
            "if_skipped": "開くものの行き先が決まりません。PCを使う作業の前に改めて聞きます",
        })

    music, video = _service_candidates(led, "music"), _service_candidates(led, "video")
    if not d["music"]["service"] or not d["video"]["service"]:
        qs.append({
            "id": "media",
            "ask": "音楽と動画はいつも何で聞いて、何で見ますか。出すモニターも一緒に",
            "explain": ("候補の source が inventory のものだけが実機で見つかった分です。"
                        "known は単に知っているだけなので、見つかったように言わないで"
                        "ください。提案があるものは「これで試しますか」の形にし、"
                        "違うものだけ言ってもらいます。"),
            "candidates": {"music": music, "video": video, "monitors": monitors},
            "proposal": {"music": _proposal(music), "video": _proposal(video)},
            "trial": ("音が出ることと画面が動くことを先に一言伝えてから、短く再生します。"
                      "配信や通話の最中なら試しません。"
                      f" python3 {DO} media.play '<検索語>' --service <id> --one-off。"
                      "検索ページを開くところまでしか通らないサービスでは、再生まで"
                      "通ったかを利用者に一言確かめます。自動で鳴ったように言いません。"),
            "confirm": (f"python3 {DO} default.set 音楽 <id> --verified --source setup"
                        f" / python3 {DO} default.set 動画 <id> --verified --source setup"
                        f" / python3 {DO} default.set 動画の出し先 <モニター> --source setup"),
            "on_failure": (f"python3 {DO} default.trial-failed 音楽 <id> --note '<理由>'。"
                           "確定せず候補へ戻し、次の計画で提案し直しません"),
            "if_skipped": "「音楽かけて」と言われたときに1つ聞きます",
            "also_ask_if_easy": "いつものプレイリストやチャンネル。すぐ出てこなければ後回しです",
        })

    if d["volume"]["normal"] is None:
        current = (led.get("candidates") or {}).get("current_volume")
        qs.append({
            "id": "volume",
            "ask": "「いつもの音量」は何%くらいにしますか",
            "candidates": [],
            "proposal": ({"id": current, "because": f"今の音量が{current}%でした"}
                         if isinstance(current, (int, float)) else None),
            "trial": (f"鳴らしたまま python3 {DO} volume.set <数値> で上げ下げして決めます。"
                      "急に大きくしません。"),
            "confirm": f"python3 {DO} default.set いつもの音量 <数値> --verified --source setup",
            "on_failure": "音声デバイスが取れているかを見ます",
            "if_skipped": "「いつもの音量にして」と言われたときに1つ聞きます",
        })

    if not d["weather"]["place"]:
        qs.append({
            "id": "weather",
            "ask": "天気はどの地点のものが要りますか",
            "candidates": [],
            "proposal": None,
            "trial": ("地点名から座標は Muse が調べて入れ、予報が実際に返るところまで"
                      f"見ます。python3 {DO} weather.set-place '<地点>' --latitude <緯度>"
                      f" --longitude <経度> --timezone <TZ> の後に python3 {DO} weather"),
            "confirm": "weather.set-place がそのまま確定です。予報が返らなければ消して理由を言います",
            "on_failure": "座標とタイムゾーンを見直します",
            "if_skipped": "天気を聞かれたときに地点を1つ聞きます",
        })

    return {
        "questions": qs[:5],
        "question_limit": 5,
        "rule": ("1つずつ聞き、その場で試して、動いたものだけ確定します。"
                 "「後で」「使わない」と言われたら食い下がらずに次へ進みます。"),
        "later": ["いつものプレイリスト／チャンネル", "小さめの音量",
                  "ブラウザとリンクの出し先", "よく開くページ",
                  "よく使うアプリの呼び方（最初に開いたときに台帳へ入ります）",
                  "ルーチンと場面", "予定の行き先"],
        "decided": {f: dig(led, f) for f in
                    ("permission_level", "work_scope.monitor",
                     "defaults.music.service", "defaults.video.service",
                     "defaults.volume.normal", "defaults.weather.place")
                    if dig(led, f) is not None},
        "inventory": {"apps": len((led.get("candidates") or {}).get("apps") or {}),
                      "monitors": len(led.get("monitors") or {}),
                      "services": len((led.get("candidates") or {}).get("services") or {}),
                      "ingested_at": (led.get("candidates") or {}).get("ingested_at")},
    }


_SECRET = re.compile(r"(password|passwd|secret|token|api[_-]?key|authorization|cookie)",
                     re.I)


def check(led):
    out = []
    if led.get("permission_level") not in (None, 2, 3):
        out.append("permission_level は 2、3、null のどれかです")
    for name in ("routines", "scenes"):
        for k, v in (led.get(name) or {}).items():
            out += [f"{name}.{k}: {e}" for e in check_overrides((v or {}).get("defaults"))]
    for k, v in (led.get("apps") or {}).items():
        if not (v or {}).get("target"):
            out.append(f"apps.{k}: target がありません（開けない登録です）")
    for k, v in (led.get("monitors") or {}).items():
        rect = (v or {}).get("rect")
        if rect is not None and not (isinstance(rect, list) and len(rect) == 4):
            out.append(f"monitors.{k}: rect は [x, y, w, h] です")

    def walk(o, path):
        if isinstance(o, dict):
            for k, v in o.items():
                if _SECRET.search(str(k)) and v:
                    out.append(f"{path}.{k}: 資格情報らしきものが台帳にあります")
                walk(v, f"{path}.{k}")
        elif isinstance(o, list):
            for i, v in enumerate(o):
                walk(v, f"{path}[{i}]")
    walk(led, "ledger")
    return out


def main(argv):
    if not argv:
        print(__doc__)
        return 2
    cmd, rest = argv[0], argv[1:]
    path = os.environ.get("WAKE_MUSE_LEDGER", LEDGER)
    if cmd == "init":
        if os.path.exists(path) and "--force" not in rest:
            print(json.dumps({"created": False, "path": path,
                              "note": "既にあるので触りません"}, ensure_ascii=False))
            return 0
        save(template(), path)
        print(json.dumps({"created": True, "path": path}, ensure_ascii=False))
        return 0
    led = load_or_template(path)
    if cmd == "ingest":
        with open(rest[0], encoding="utf-8") as f:
            inv = json.load(f)
        added = ingest(led, inv, source=os.path.basename(rest[0]))
        save(led, path)
        print(json.dumps({"ingested": added,
                          "note": "候補です。既定値は1つも決めていません"},
                         ensure_ascii=False, indent=2))
        return 0
    if cmd == "setup":
        print(json.dumps(setup_plan(led), ensure_ascii=False, indent=2))
        return 0
    if cmd == "check":
        problems = check(led)
        print(json.dumps({"ok": not problems, "problems": problems},
                         ensure_ascii=False, indent=2))
        return 1 if problems else 0
    if cmd == "get":
        print(json.dumps(dig(led, rest[0]) if rest else led,
                         ensure_ascii=False, indent=2))
        return 0
    print(f"知らないコマンドです: {cmd}", file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
