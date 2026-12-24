#!/usr/bin/env python3
"""wake-muse の中継（PocketBase）へコマンドを置いて結果を待つ、Muse側の道具。

使い方:
    WAKE_MUSE_URL=https://your-pc.your-tailnet.ts.net \
    WAKE_MUSE_EMAIL=... WAKE_MUSE_PASSWORD=... \
    python3 muse_bridge.py capture --payload '{"target":"rect","x":0,"y":0,"w":1280,"h":720,"maxWidth":1280,"format":"jpeg"}' --out shot.jpg

資格情報は環境変数か、Muse側の安全な保管から渡す。ファイルやログには書かない。
声の命令はここではなく setup/voice/do.py を通す。こちらは生のシェルや
撮影、入力といった通常のPC作業の口で、始める前の確認を通してから使う。
アプリは範囲を強制しないので、作業場所の矩形やパスは台帳から解決して渡す。
普通の命令には --timeout で期限を付け、長いと分かっているものだけ長くする。
"""
import argparse, json, os, sys, time, urllib.request, urllib.error, mimetypes, uuid

BASE = os.environ.get("WAKE_MUSE_URL", "").rstrip("/")

def request(method, path, token=None, body=None, raw=False, content_type="application/json"):
    req = urllib.request.Request(BASE + path, method=method)
    if token:
        req.add_header("Authorization", token)
    data = None
    if body is not None:
        data = body if isinstance(body, bytes) else json.dumps(body).encode()
        req.add_header("Content-Type", content_type)
    try:
        with urllib.request.urlopen(req, data=data, timeout=30) as res:
            payload = res.read()
            return payload if raw else (json.loads(payload) if payload else {})
    except urllib.error.HTTPError as e:
        raise SystemExit(f"{method} {path} -> {e.code}: {e.read().decode(errors='replace')[:500]}")

def auth():
    if not BASE.startswith("https://"):
        raise SystemExit("WAKE_MUSE_URL は https のURLにしてください")
    email, password = os.environ.get("WAKE_MUSE_EMAIL"), os.environ.get("WAKE_MUSE_PASSWORD")
    if not email or not password:
        raise SystemExit("WAKE_MUSE_EMAIL と WAKE_MUSE_PASSWORD が要ります")
    return request("POST", "/api/collections/muse_users/auth-with-password",
                   body={"identity": email, "password": password})["token"]

def multipart(fields, file_field=None, file_path=None):
    boundary = uuid.uuid4().hex
    out = b""
    for k, v in fields.items():
        out += f"--{boundary}\r\nContent-Disposition: form-data; name=\"{k}\"\r\n\r\n{v}\r\n".encode()
    if file_path:
        name = os.path.basename(file_path)
        ctype = mimetypes.guess_type(name)[0] or "application/octet-stream"
        out += (f"--{boundary}\r\nContent-Disposition: form-data; name=\"{file_field}\"; "
                f"filename=\"{name}\"\r\nContent-Type: {ctype}\r\n\r\n").encode()
        out += open(file_path, "rb").read() + b"\r\n"
    out += f"--{boundary}--\r\n".encode()
    return out, f"multipart/form-data; boundary={boundary}"

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("kind", choices=["shell", "capture", "input", "uia", "file", "verb", "status"])
    ap.add_argument("--command", default="")
    ap.add_argument("--payload", default="")
    ap.add_argument("--cwd", default="")
    ap.add_argument("--purpose", default="")
    ap.add_argument("--attach", help="file のときに送るファイル")
    ap.add_argument("--out", help="結果の添付（キャプチャ等）の保存先")
    ap.add_argument("--timeout", type=int, default=120)
    ap.add_argument("--elevate", action="store_true", help="管理者モード中だけ。レベル3で本人が始めたときに限る")
    a = ap.parse_args()
    token = auth()

    if a.kind == "status":
        items = request("GET", "/api/collections/muse_session/records?perPage=1", token).get("items", [])
        print(json.dumps(items[0] if items else {"error": "ハートビートがありません"}, ensure_ascii=False, indent=2))
        return

    # 待つのをやめた後で走り出さないように、始めてよい期限を待つ秒数に揃える。
    # 始まった後の実行は止めない
    options = json.dumps({"valid_for_sec": a.timeout, "queue_timeout_sec": a.timeout})
    if a.kind == "verb" and '"meta"' in a.payload:
        options = ""   # 動詞は payload の meta に期限を持つ。options を付けると meta が読まれない
    fields = {"kind": a.kind, "status": "pending", "command": a.command, "payload": a.payload,
               "cwd": a.cwd, "purpose": a.purpose, "elevate": "true" if a.elevate else "false",
               "options": options}
    if a.attach:
        body, ctype = multipart(fields, "attachment", a.attach)
        record = request("POST", "/api/collections/muse_commands/records", token, body, content_type=ctype)
    else:
        record = request("POST", "/api/collections/muse_commands/records", token,
                         {**fields, "elevate": bool(a.elevate)})
    rid = record["id"]
    deadline = time.time() + a.timeout
    while time.time() < deadline:
        time.sleep(1)
        record = request("GET", f"/api/collections/muse_commands/records/{rid}", token)
        # queued は順番待ちで、まだ終わっていない
        if record.get("status") not in ("pending", "queued", "running"):
            break
    else:
        raise SystemExit(f"タイムアウト。コマンド {rid} は {record.get('status')} のままです。"
                         "running なら実行は続いています。送り直す前に結果を確かめてください")

    if a.out and record.get("attachment"):
        # protected なファイルは Authorization ヘッダだけでは404になる。
        # 短命のファイルトークンを先に取って ?token= で渡す（実機で確認済み）。
        import urllib.parse
        file_token = request("POST", "/api/files/token", token, {})["token"]
        data = request("GET", f"/api/files/muse_commands/{rid}/{record['attachment']}"
                              f"?token={urllib.parse.quote(file_token)}", raw=True)
        open(a.out, "wb").write(data)
        print(f"attachment: {a.out} ({len(data)} bytes)", file=sys.stderr)
    print(json.dumps({k: record.get(k) for k in
                      ("id", "kind", "status", "exit_code", "stdout", "stderr", "attachment")},
                     ensure_ascii=False, indent=2))
    sys.exit(0 if record.get("status") == "done" else 1)

if __name__ == "__main__":
    main()
