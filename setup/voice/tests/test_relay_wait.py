"""順番待ちを終わったと取り違えないことと、期限を付けて送ることの確認。"""
import contextlib, io, json, os, sys, unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, os.path.dirname(os.path.dirname(HERE)))
import do
import muse_bridge


class Relay:
    """置かれた命令を控え、決めた順に状態を返す。"""
    def __init__(self, *states, **final):
        self.states, self.final, self.sent, self.deleted = list(states), final, None, False

    def __call__(self, method, path, token=None, body=None, **kw):
        if method == "POST":
            self.sent = body
            return {"id": "r1", "status": "pending"}
        if method == "DELETE":
            self.deleted = True
            return {}
        state = self.states.pop(0) if len(self.states) > 1 else self.states[0]
        return {"id": "r1", "status": state, **(self.final if state == "done" else {})}


class VoiceSide(unittest.TestCase):
    def test_queued_is_not_finished(self):
        relay = Relay("queued", "running", "done",
                      result=json.dumps({"verb_result": {"ok": True, "data": {}}}))
        with mock.patch.object(do, "_auth", lambda: "t"), mock.patch.object(do, "_request", relay), \
                mock.patch.object(do.time, "sleep", lambda s: None):
            got = do.send("status", [do.step("status", "status")], {})
        self.assertEqual(got.get("_results"), [{"ok": True, "data": {}}])
        self.assertFalse(relay.deleted)


class BridgeSide(unittest.TestCase):
    def run_main(self, relay, *argv, now=None):
        out = io.StringIO()
        with mock.patch.object(muse_bridge, "auth", lambda: "t"), \
                mock.patch.object(muse_bridge, "request", relay), \
                mock.patch.object(muse_bridge.time, "sleep", lambda s: None), \
                mock.patch.object(muse_bridge.time, "time", now or muse_bridge.time.time), \
                mock.patch.object(sys, "argv", ["muse_bridge.py", *argv]), \
                contextlib.redirect_stdout(out), self.assertRaises(SystemExit) as stop:
            muse_bridge.main()
        return stop.exception.code, out.getvalue()

    def test_queued_is_not_finished(self):
        code, out = self.run_main(Relay("queued", "queued", "running", "done", stdout="ok"),
                                  "shell", "--command", "x")
        self.assertEqual(code, 0)
        self.assertEqual(json.loads(out)["stdout"], "ok")

    def test_expiry_matches_the_wait(self):
        relay = Relay("done")
        self.run_main(relay, "shell", "--command", "x", "--timeout", "45")
        self.assertEqual(json.loads(relay.sent["options"]),
                         {"valid_for_sec": 45, "queue_timeout_sec": 45})

    def test_verb_meta_is_not_overridden(self):
        relay = Relay("done")
        self.run_main(relay, "verb", "--payload", '{"verb":"status","meta":{"valid_for_sec":90}}')
        self.assertEqual(relay.sent["options"], "")

    def test_timeout_while_queued_says_so(self):
        clock = iter(range(0, 1000, 10))
        code, _ = self.run_main(Relay("queued"), "shell", "--timeout", "30", now=lambda: next(clock))
        self.assertIn("queued", code)


if __name__ == "__main__":
    unittest.main()
